using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// One task fixes a red main, the others wait for it (Deskbar task fdf06e82, RepoWatch.RedMain.cs). Pure rules over a
// board, the watch's memory and what gh said, as in RepoWatchTests.
public sealed class RepoWatchRedMainTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    const string Repository = "appifysheets/deskbar";

    static readonly PullRequestLink Pr1 = new("AppifySheets", "Deskbar", 1);
    static readonly PullRequestLink Pr2 = new("AppifySheets", "Deskbar", 2);
    static readonly PullRequestLink Pr3 = new("AppifySheets", "Deskbar", 3);

    // A board of tasks, one per pull request given, each with a session and In progress (as RepoWatchTests builds it).
    static (TaskBoard Board, IReadOnlyList<Guid> Ids) Board(params PullRequestLink[] links)
    {
        var board = TaskBoard.Empty;
        var ids = new List<Guid>();
        foreach (var link in links)
        {
            var made = board.Create($"Task for {link.Number}", Maybe<Guid>.None, new TaskSession($"s{link.Number}", @"C:\x", Now, Maybe<DateTimeOffset>.None), Now, Guid.NewGuid()).Value;
            board = made.Board.AddPullRequest(made.Task.Id, link, Now).Value;
            ids.Add(made.Task.Id);
        }
        return (board, ids);
    }

    // Main's head with the given checks, by name and state.
    static MainFacts MainAt(string head, params (string Name, CheckState State)[] checks) =>
        new("main", head, checks.Select(c => new MainCheck(c.Name, $"https://github.com/AppifySheets/Deskbar/actions/runs/1/job/{c.Name}", c.State)).ToValueList());

    static readonly MainFacts RedMain = MainAt("bad0000001", ("plan", CheckState.Passed), ("build", CheckState.Failed));
    static readonly MainFacts GreenMain = MainAt("good000001", ("plan", CheckState.Passed), ("build", CheckState.Passed));

    // An open pull request on main with its head's checks, and main's head as the same answer saw it.
    static PullFacts Open(PullRequestLink link, HeadChecks checks, Maybe<MainFacts> main, string head = "head000001") =>
        new PullFacts(link, PullRequestState.Open, Mergeable.Mergeable, "main", "base1", Maybe<string>.None)
        {
            HeadCommit = head,
            Checks = checks,
            Main = main,
        };

    static RepoWatchStep Poll(RepoWatchState state, TaskBoard board, params PullFacts[] facts) =>
        RepoWatch.Poll(state, board, Repository, facts, Now);

    // A cancelled run is not red: release.yml cancels an older build when a newer merge lands, and GitHub's rollup then
    // says FAILURE for a commit nothing is wrong with (measured on main's 2a15de1c, 2026-12-12).
    [Fact]
    public void CancelledOrSkippedChecksAreNotARedMain()
    {
        var (board, _) = Board(Pr1);
        var cancelled = MainAt("c1", ("plan", CheckState.Other), ("build", CheckState.Other));

        var step = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, cancelled));

        Assert.Empty(step.State.RedMains);
        Assert.Empty(step.Nudges);
    }

    // Main red, nobody owns the fix: of two pull requests failing in one poll, the first task takes the fix, the second is
    // told the owner by name and to compare its failure with main's.
    [Fact]
    public void FirstFailingTaskOwnsTheFixAndTheOthersWait()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var running = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain), Open(Pr2, HeadChecks.Pending, RedMain));
        Assert.Empty(running.Nudges);
        Assert.True(running.State.RedMains[Repository].Owner.HasNoValue);

        var failed = Poll(running.State, board, Open(Pr1, HeadChecks.Failure, RedMain), Open(Pr2, HeadChecks.Failure, RedMain));

        var owner = Assert.Single(failed.Nudges, n => n.TaskId == ids[0]).Text;
        Assert.Contains("Main is red too: build failed on main at bad0000 (https://github.com/AppifySheets/Deskbar/actions/runs/1/job/build)", owner);
        Assert.Contains("no task owned its fix yet, so you do", owner);
        Assert.Contains("in a pull request of its own off main", owner);
        // The task that takes the fix by failing first skips a full usage pace; the one told to compare waits its turn.
        Assert.True(Assert.Single(failed.Nudges, n => n.TaskId == ids[0]).MainIsRed);
        Assert.False(Assert.Single(failed.Nudges, n => n.TaskId == ids[1]).MainIsRed);

        var waiter = Assert.Single(failed.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns that fix", waiter);
        Assert.Contains("if it is the same failure, leave it alone", waiter);
        Assert.Contains("If it is a different failure, fix it and push as usual", waiter);

        var red = failed.State.RedMains[Repository];
        Assert.Equal(ids[0], red.Owner.Value);
        Assert.Equal([new StoodDown(ids[1], Pr2)], red.Told);
    }

    // Main not red: a failure gets the usual "fix it and push".
    [Fact]
    public void AFailureOnAGreenMainIsTheUsualText()
    {
        var (board, _) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, GreenMain));

        var text = Assert.Single(Poll(running.State, board, Open(Pr1, HeadChecks.Failure, GreenMain)).Nudges).Text;

        Assert.DoesNotContain("Main is red", text);
        Assert.Contains("fix it and push", text);
    }

    // Checks that had already failed when main went red, with no merge to blame (a person merged): the first such task
    // owns the fix (review finding: telling them all to wait left nobody fixing main), the other is told at once to leave
    // main's failure alone. When main is green again both hear it, the waiting one with the command that reruns its checks.
    [Fact]
    public void AlreadyFailingTasksOwnOrWaitAndHearWhenMainIsGreen()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var failing = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Failure, GreenMain), Open(Pr2, HeadChecks.Failure, GreenMain));
        Assert.Empty(failing.Nudges);

        var red = Poll(failing.State, board, Open(Pr1, HeadChecks.Failure, RedMain), Open(Pr2, HeadChecks.Failure, RedMain));

        var owner = Assert.Single(red.Nudges, n => n.TaskId == ids[0]).Text;
        Assert.Contains("Main is red: build failed on main at bad0000", owner);
        Assert.Contains("no task owned its fix yet, so you do", owner);
        var wait = Assert.Single(red.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns its fix", wait);
        Assert.Contains("The checks on Deskbar PR #2 failed earlier", wait);
        Assert.Empty(Poll(red.State, board, Open(Pr1, HeadChecks.Failure, RedMain), Open(Pr2, HeadChecks.Failure, RedMain)).Nudges);

        var green = Poll(red.State, board, Open(Pr1, HeadChecks.Failure, GreenMain), Open(Pr2, HeadChecks.Failure, GreenMain));

        Assert.Contains("You owned its fix", Assert.Single(green.Nudges, n => n.TaskId == ids[0]).Text);
        var text = Assert.Single(green.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains("Main is green again: build passed on main at good000.", text);
        Assert.Contains("gh pr update-branch 2 --repo AppifySheets/Deskbar --rebase", text);
        Assert.Empty(green.State.RedMains);
    }

    // The owner leaves flight while a task waits: the waiting task takes the fix and hears so (review finding: told to
    // push nothing, it would never fail afresh and pick the fix up that way).
    [Fact]
    public void AWaitingTaskInheritsTheFixWhenTheOwnerLeaves()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var failing = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Failure, GreenMain), Open(Pr2, HeadChecks.Failure, GreenMain));
        var red = Poll(failing.State, board, Open(Pr1, HeadChecks.Failure, RedMain), Open(Pr2, HeadChecks.Failure, RedMain));
        var done = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;

        var step = Poll(red.State, done, Open(Pr2, HeadChecks.Failure, RedMain));

        Assert.Contains("no task owns its fix any more, so you do now", Assert.Single(step.Nudges, n => n.TaskId == ids[1]).Text);
        Assert.Equal(ids[1], step.State.RedMains[Repository].Owner.Value);
        Assert.Empty(step.State.RedMains[Repository].Told);
    }

    // Deskbar-reports #172: a red main holds merges back until its check passes, so one whose fix renamed the job would hold
    // them for good. Once the red check is gone from main and main passes, it lets go; a skipped or running one does not.
    [Fact]
    public void ARedMainWhoseCheckIsGoneFromMainHoldsNoMerge()
    {
        var (board, _) = Board(Pr1);
        var red = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State;
        bool Held(MainFacts main) =>
            RepoWatch.HeldByRedMain(Pr2, Poll(red, board, Open(Pr1, HeadChecks.Pending, main)).State, board, Now).HasValue;

        Assert.True(Held(RedMain));
        Assert.True(Held(MainAt("docs000001", ("plan", CheckState.Passed), ("build", CheckState.Other))));
        Assert.True(Held(MainAt("runs000001", ("plan", CheckState.Passed), ("compile", CheckState.Running))));
        Assert.False(Held(MainAt("renamed001", ("plan", CheckState.Passed), ("compile", CheckState.Passed))));
        Assert.False(Held(GreenMain));
    }

    // A red main not seen for a while (Deskbar restarted, the PC slept) still tells its waiters when main is green (task
    // 53e2e06b): on 2026-12-14 iam.ge tasks told to wait never heard the green, because each restart dropped the waiting list.
    [Fact]
    public void AStaleRedMainStillTellsItsWaitersWhenMainIsGreen()
    {
        var (board, ids) = Board(Pr1);
        var red = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain));
        var stale = red.State with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now.AddHours(-12) },
            RedMains = new Dictionary<string, RedMain> { [Repository] = red.State.RedMains[Repository] with { Told = [new StoodDown(ids[0], Pr1)] } },
        };

        var green = Poll(stale, board, Open(Pr1, HeadChecks.Pending, GreenMain));

        Assert.Contains("Main is green again", Assert.Single(green.Nudges).Text);
        Assert.Empty(green.State.RedMains);
    }

    // A restored red main (no poll since the restart) that is still red on the same check keeps its owner, and nobody is
    // told anything again (report #80: every restart used to tell the owner afresh).
    [Fact]
    public void ARestoredRedMainOnTheSameCheckKeepsItsOwnerWithoutAWord()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var restored = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain>
            {
                [Repository] = new RedMain("main", "bad0000001", ["build"], "https://run/1", Now.AddHours(-3))
                {
                    Head = "bad0000001", Owner = ids[0], Told = [new StoodDown(ids[1], Pr2)],
                },
            },
        };

        var step = Poll(restored, board, Open(Pr1, HeadChecks.Pending, RedMain), Open(Pr2, HeadChecks.Pending, RedMain));

        Assert.Empty(step.Nudges);
        Assert.Equal(ids[0], step.State.RedMains[Repository].Owner.Value);
        Assert.Equal([new StoodDown(ids[1], Pr2)], step.State.RedMains[Repository].Told);
    }

    // A stale red main whose main is now red on another check is a new red: it starts afresh with its own owner, and the
    // tasks waiting on the old one keep waiting, now for this one's green.
    [Fact]
    public void AStaleRedMainOnOtherChecksStartsAfreshAndKeepsItsWaiters()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var old = new RedMain("main", "old0000001", ["publish"], "https://run/0", Now.AddDays(-1)) { Head = "old0000001", Told = [new StoodDown(ids[1], Pr2)] };
        var stale = RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now.AddHours(-12) },
            RedMains = new Dictionary<string, RedMain> { [Repository] = old },
        };
        var failing = Poll(stale with { RedMains = new Dictionary<string, RedMain>() }, board, Open(Pr1, HeadChecks.Failure, GreenMain)).State;

        var step = Poll(failing with { LastSuccess = stale.LastSuccess, RedMains = stale.RedMains }, board, Open(Pr1, HeadChecks.Failure, RedMain));

        var red = step.State.RedMains[Repository];
        Assert.Equal(["build"], red.Checks);
        Assert.Equal(ids[0], red.Owner.Value);
        Assert.Contains(new StoodDown(ids[1], Pr2), red.Told);
        Assert.Contains("no task owned its fix yet, so you do", Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text);
    }

    // A stale red main whose main has moved on to a newer red head is a new red, even on the same check (review finding):
    // last week's red on "build" must not swallow this week's, leaving its silent owner in charge of a red it never heard of.
    [Fact]
    public void AStaleRedMainAtAnOlderHeadStartsAfresh()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var old = new RedMain("main", "old0000001", ["build"], "https://run/0", Now.AddDays(-7)) { Head = "old0000001", Owner = ids[1] };
        var failing = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Failure, GreenMain)).State;
        var stale = failing with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now.AddDays(-7) },
            RedMains = new Dictionary<string, RedMain> { [Repository] = old },
        };

        var step = Poll(stale, board, Open(Pr1, HeadChecks.Failure, RedMain));

        var red = step.State.RedMains[Repository];
        Assert.Equal("bad0000001", red.Since);
        Assert.Equal(Now, red.At);
        Assert.Equal(ids[0], red.Owner.Value);
        Assert.Contains("Main is red", Assert.Single(step.Nudges).Text);
    }

    // A red main on a default branch that has since changed name is dropped, so reds on the new branch are seen.
    [Fact]
    public void ARedMainOnARenamedDefaultBranchIsDropped()
    {
        var (board, _) = Board(Pr1);
        var old = new RedMain("master", "old0000001", ["build"], "https://run/0", Now.AddHours(-1)) { Head = "old0000001" };

        var step = Poll(RepoWatchState.Empty with { RedMains = new Dictionary<string, RedMain> { [Repository] = old } }, board,
            Open(Pr1, HeadChecks.Pending, GreenMain));

        Assert.Empty(step.State.RedMains);
    }

    // A task whose merge's run failed on the red main waited with a merged pull request: at green it is told to carry on
    // after its merge, not to rerun the checks of a pull request that is closed, and to fix its status line.
    [Fact]
    public void AMergedWaiterHearsToCarryOnAfterItsMerge()
    {
        var (board, ids) = Board(Pr1, Pr3);
        var owned = Poll(Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State, board, Open(Pr1, HeadChecks.Failure, RedMain));
        var merge = new FollowedMerge(ids[1], Pr3, "merge3", Now.AddMinutes(-20)) { Base = "main" };
        var waits = RepoWatch.Follow(owned.State with { Following = [merge] }, merge, [new RunFacts("Release", "https://run/9", true, "failure")], Now, board: board);

        var green = Poll(waits.State, board, Open(Pr1, HeadChecks.Failure, GreenMain));

        var text = Assert.Single(green.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains("Deskbar PR #3 is merged, so the green main carries it", text);
        Assert.DoesNotContain("update-branch", text);
        Assert.Contains("Update your task's status line", text);
    }

    // The red mains are saved and read back whole (RedMainsFile): owner, awaited culprit, held nudge and the waiting list.
    [Fact]
    public void RedMainsRoundTripThroughTheirFile()
    {
        var owner = Guid.NewGuid();
        var waiter = Guid.NewGuid();
        var reds = new Dictionary<string, RedMain>
        {
            [Repository] = new RedMain("main", "bad0000001", ["build", "test"], "https://run/1", Now)
            {
                Head = "bad0000002", Owner = owner, Held = "Main is red", Told = [new StoodDown(waiter, Pr2), new StoodDown(waiter, Pr3) { Merged = true }], Landed = [Pr1.Key], Sharers = [Guid.NewGuid()],
                FixTask = Guid.NewGuid(), FixTaskReleased = true, HandedBack = [Guid.NewGuid()],
            },
        };

        var back = RedMainsFile.Parse(RedMainsFile.Serialize(reds));

        Assert.Equal(reds[Repository], back[Repository]);
        Assert.Empty(RedMainsFile.Parse("[]"));
    }

    // A breaker whose failure never showed on main (main seen passing since) does not own a later, unrelated red.
    [Fact]
    public void APassingMainClearsTheBreaker()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var merge = new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-20)) { Base = "main" };
        var follow = RepoWatch.Follow(RepoWatchState.Empty with { Following = [merge] }, merge,
            [new RunFacts("Release", "https://run/9", true, "failure")], Now, board: board);

        var passed = Poll(follow.State, board, Open(Pr2, HeadChecks.Pending, GreenMain));

        Assert.Empty(passed.State.Breakers);
        Assert.Empty(Poll(passed.State, board, Open(Pr2, HeadChecks.Pending, RedMain)).Nudges);
    }

    // A merge that skipped the build (docs only) passes its other checks, but the test that broke has not run: main stays red.
    [Fact]
    public void AHeadThatSkippedTheFailedCheckLeavesMainRed()
    {
        var (board, _) = Board(Pr1);
        var red = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain));
        var docsOnly = MainAt("docs000001", ("plan", CheckState.Passed), ("build", CheckState.Other));

        var step = Poll(red.State, board, Open(Pr1, HeadChecks.Pending, docsOnly));

        Assert.True(step.State.RedMains.ContainsKey(Repository));
        Assert.Empty(step.Nudges);
    }

    // The owner hears that main is green again too, and an owner that left flight gives the fix to the next failing task.
    [Fact]
    public void OwnerHearsGreenAndAClosedOwnerHandsTheFixOn()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var running = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain));
        var owned = Poll(running.State, board, Open(Pr1, HeadChecks.Failure, RedMain));
        Assert.Equal(ids[0], owned.State.RedMains[Repository].Owner.Value);

        var green = Poll(owned.State, board, Open(Pr1, HeadChecks.Failure, GreenMain));
        Assert.Contains("You owned its fix", Assert.Single(green.Nudges, n => n.TaskId == ids[0]).Text);

        var closed = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;
        var pending2 = Poll(owned.State, closed, Open(Pr2, HeadChecks.Pending, RedMain));
        Assert.True(pending2.State.RedMains[Repository].Owner.HasNoValue);
        var failed2 = Poll(pending2.State, closed, Open(Pr2, HeadChecks.Failure, RedMain));
        Assert.Contains("no task owned its fix yet, so you do", Assert.Single(failed2.Nudges).Text);
    }

    // A merge whose run fails before the poll sees main red is kept as the breaker; when main goes red it owns the fix
    // and hears so, and the next failing task waits for it.
    [Fact]
    public void TheBreakerOwnsTheFixOnceMainIsSeenRed()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var merge = new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-20)) { Base = "main" };
        var followed = RepoWatchState.Empty with { Following = [merge] };

        var follow = RepoWatch.Follow(followed, merge, [new RunFacts("Release", "https://run/9", true, "failure")], Now, board: board);
        Assert.Equal(ids[0], follow.State.Breakers[$"{Repository}|main"].TaskId);

        var red = Poll(follow.State, board, Open(Pr2, HeadChecks.Pending, RedMain));

        var nudge = Assert.Single(red.Nudges);
        Assert.Equal(ids[0], nudge.TaskId);
        Assert.Contains("the failure your merge's run found. You own its fix.", nudge.Text);
        Assert.Empty(red.State.Breakers);

        var failed = Poll(red.State, board, Open(Pr2, HeadChecks.Failure, RedMain));
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns that fix", Assert.Single(failed.Nudges).Text);
    }

    // Main already red and owned: a merge whose run fails too is told the owner and remembered for green; with no owner
    // it takes the fix.
    [Fact]
    public void ARedRunOnARedMainOwnsOrWaits()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var running = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain));
        var merge = new FollowedMerge(ids[2], Pr3, "merge3", Now.AddMinutes(-20)) { Base = "main" };
        var red = new RunFacts("Release", "https://run/9", true, "failure");

        var unowned = RepoWatch.Follow(running.State with { Following = [merge] }, merge, [red], Now, board: board);
        Assert.Contains("Main is red with it", Assert.Single(unowned.Nudges).Text);
        Assert.Equal(ids[2], unowned.State.RedMains[Repository].Owner.Value);
        // The owner's news skips a full usage pace; a task told to leave it to the owner waits its turn (task b2b6e226).
        Assert.True(Assert.Single(unowned.Nudges).MainIsRed);

        var owned = running.State with
        {
            Following = [merge],
            RedMains = new Dictionary<string, RedMain> { [Repository] = running.State.RedMains[Repository] with { Owner = ids[1] } },
        };
        var waits = RepoWatch.Follow(owned, merge, [red], Now, board: board);
        Assert.Contains($"task {ids[1].ToString()[..8]} \"Task for 2\" owns its fix", Assert.Single(waits.Nudges).Text);
        Assert.Equal([new StoodDown(ids[2], Pr3) { Merged = true }], waits.State.RedMains[Repository].Told);
        Assert.False(Assert.Single(waits.Nudges).MainIsRed);
    }

    // ONE RUN, SEVERAL MERGES (Deskbar-reports #135): a run that carries two merges ends both follows red before the poll
    // sees main red. The first stays the breaker and owns the fix, told to check that its merge broke it; the second is told
    // how to take the fix if its merge did, and waits for the green.
    [Fact]
    public void ARunCarryingSeveralMergesKeepsTheFirstBreakerAndTellsTheOthersHowToTake()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var head = new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-20)) { Base = "main" };
        var earlier = new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-25)) { Base = "main" };
        var run = new RunFacts("Build", "https://run/9", true, "failure");

        var first = RepoWatch.Follow(RepoWatchState.Empty with { Following = [head, earlier] }, head, [run], Now, board: board);
        var second = RepoWatch.Follow(first.State, earlier, [run], Now, board: board);

        var breaker = second.State.Breakers[$"{Repository}|main"];
        Assert.Equal(ids[0], breaker.TaskId);
        Assert.Equal([new StoodDown(ids[1], Pr2) { Merged = true }], breaker.Others);
        var told = Assert.Single(second.Nudges).Text;
        Assert.Contains($"The merge of task {ids[0].ToString()[..8]} \"Task for 1\" failed on main just before this one", told);
        Assert.Contains("task red-main take --session", told);

        var red = Poll(second.State, board, Open(Pr3, HeadChecks.Pending, RedMain));

        var owner = Assert.Single(red.Nudges);
        Assert.Equal(ids[0], owner.TaskId);
        Assert.Contains("One run can carry several merges", owner.Text);
        Assert.Contains("Until one does, the fix stays yours.", owner.Text);
        Assert.Equal([new StoodDown(ids[1], Pr2) { Merged = true }], red.State.RedMains[Repository].Told);
    }

    // The task whose merge did break main takes the fix (report #135): it owns it now, and the task Deskbar had named waits
    // like any other, told to leave main's failure alone, and hears when main is green.
    [Fact]
    public void ATaskWhoseMergeBrokeMainTakesTheFix()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var head = new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-20)) { Base = "main" };
        var earlier = new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-25)) { Base = "main" };
        var run = new RunFacts("Build", "https://run/9", true, "failure");
        var first = RepoWatch.Follow(RepoWatchState.Empty with { Following = [head, earlier] }, head, [run], Now, board: board);
        var red = Poll(RepoWatch.Follow(first.State, earlier, [run], Now, board: board).State, board, Open(Pr3, HeadChecks.Pending, RedMain));

        var taken = RepoWatch.TakeRedMain(red.State, board, ids[1], Maybe<string>.None).Value;

        var now = taken.State.RedMains[Repository];
        Assert.Equal(ids[1], now.Owner.Value);
        Assert.Equal([ids[0]], now.Told.Select(s => s.TaskId));
        Assert.Contains("You own main's fix now: build failed on main at bad0000", taken.Text);
        var before = Assert.Single(taken.Nudges);
        Assert.Equal(ids[0], before.TaskId);
        Assert.Contains($"task {ids[1].ToString()[..8]} \"Task for 2\" took main's fix", before.Text);

        var green = Poll(taken.State, board, Open(Pr3, HeadChecks.Pending, GreenMain));
        Assert.Contains("Main is green again", Assert.Single(green.Nudges, n => n.TaskId == ids[0]).Text);
        Assert.Contains("You owned its fix", Assert.Single(green.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // Nothing to take where Deskbar knows of no red main in the task's repositories; taking one it owns changes nothing.
    [Fact]
    public void TakingTheFixNeedsARedMainInTheTasksRepositories()
    {
        var (board, ids) = Board(Pr1, Pr2);
        Assert.Contains("knows of no red main", RepoWatch.TakeRedMain(RepoWatchState.Empty, board, ids[0], Maybe<string>.None).Error);

        var owned = Poll(Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State, board, Open(Pr1, HeadChecks.Failure, RedMain));
        var again = RepoWatch.TakeRedMain(owned.State, board, ids[0], Maybe<string>.None).Value;
        Assert.Empty(again.Nudges);
        Assert.Contains("You own main's fix already", again.Text);
        Assert.Contains("knows of no red main in other/repo",
            RepoWatch.TakeRedMain(owned.State, board, ids[0], "other/repo").Error);
    }

    // RED MAIN WITH MORE THAN ONE CAUSE (Deskbar-reports #139): one run failed two tests, each broken by another merge.
    // The task that takes the fix does not make the previous owner close its own fix outright: that one is told to keep
    // it and share if its merge broke a part too. Sharing keeps the owner, takes the sharer off the waiting list, tells
    // the owner to leave that part alone, and both hear when main is green.
    [Fact]
    public void ARedRunWithTwoCausesIsFixedByBothTasks()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var head = new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-20)) { Base = "main" };
        var earlier = new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-25)) { Base = "main" };
        var run = new RunFacts("Build", "https://run/9", true, "failure");
        var first = RepoWatch.Follow(RepoWatchState.Empty with { Following = [head, earlier] }, head, [run], Now, board: board);
        var red = Poll(RepoWatch.Follow(first.State, earlier, [run], Now, board: board).State, board, Open(Pr3, HeadChecks.Pending, RedMain));
        var taken = RepoWatch.TakeRedMain(red.State, board, ids[1], Maybe<string>.None).Value;

        var toldBefore = Assert.Single(taken.Nudges).Text;
        Assert.Contains("If your merge broke none of it", toldBefore);
        Assert.Contains("task red-main share", toldBefore);

        var shared = RepoWatch.TakeRedMain(taken.State, board, ids[0], Maybe<string>.None, share: true).Value;

        var now = shared.State.RedMains[Repository];
        Assert.Equal(ids[1], now.Owner.Value);
        Assert.Equal([ids[0]], now.Sharers);
        Assert.Equal([ids[1], ids[0]], now.Fixers);
        Assert.DoesNotContain(now.Told, s => s.TaskId == ids[0]);
        Assert.Contains("You fix a part of main's red now", shared.Text);
        var owner = Assert.Single(shared.Nudges);
        Assert.Equal(ids[1], owner.TaskId);
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" fixes a part of main's red", owner.Text);
        Assert.Contains("You fix a part of main's red already", RepoWatch.TakeRedMain(shared.State, board, ids[0], Maybe<string>.None, share: true).Value.Text);

        // Both fixes count as red-main fixes in the Inbox; the waiting task (Pr3's) waits on each.
        var fixes = RedMainFixes.Of(shared.State, board);
        Assert.Equal(new[] { ids[0], ids[1] }.Order(), fixes.Keys.Order());

        var green = Poll(shared.State, board, Open(Pr3, HeadChecks.Pending, GreenMain));
        Assert.Contains("You owned its fix", Assert.Single(green.Nudges, n => n.TaskId == ids[1]).Text);
        Assert.Contains("You fixed a part of it", Assert.Single(green.Nudges, n => n.TaskId == ids[0]).Text);
    }

    // THE OWNER GIVES BACK WHAT IT DID NOT BREAK (Deskbar-reports #171): its share asks each merged waiter once per red
    // head, links its open fix (main's own run hides the failures behind the compile error), and keeps the owner. The
    // asked task shares its part as any other, and the owner hears so.
    [Fact]
    public void TheOwnerAsksTheMergedWaitersToFixTheirParts()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var state = OwnedRed(ids[0], new StoodDown(ids[1], Pr2) { Merged = true }, new StoodDown(ids[2], Pr3)) with
        {
            Seen = new Dictionary<string, PullRequestState> { [Pr1.Key] = PullRequestState.Open, [Pr3.Key] = PullRequestState.Open },
        };

        var asked = RepoWatch.TakeRedMain(state, board, ids[0], Maybe<string>.None, share: true).Value;

        // The waiter whose pull request is still open has nothing on main, so only the merged one is asked.
        var nudge = Assert.Single(asked.Nudges);
        Assert.Equal(ids[1], nudge.TaskId);
        Assert.Contains("check whether Deskbar PR #2 broke one of them", nudge.Text);
        Assert.Contains($"{Pr1.Url}/checks", nudge.Text);
        Assert.Contains("task red-main share --session", nudge.Text);
        Assert.False(nudge.MainIsRed);
        Assert.Contains("You still own main's fix", asked.Text);
        Assert.Equal(ids[0], asked.State.RedMains[Repository].Owner.Value);

        // The same head again: nobody is woken twice.
        var again = RepoWatch.TakeRedMain(asked.State, board, ids[0], Maybe<string>.None, share: true).Value;
        Assert.Empty(again.Nudges);
        Assert.Contains("already asked", again.Text);

        // Main failing on a newer commit may fail on something else, so the owner can ask again.
        var newer = Poll(asked.State, board, Open(Pr1, HeadChecks.Pending, MainAt("bad0000002", ("build", CheckState.Failed))));
        Assert.Single(RepoWatch.TakeRedMain(newer.State, board, ids[0], Maybe<string>.None, share: true).Value.Nudges);

        var shared = RepoWatch.TakeRedMain(asked.State, board, ids[1], Maybe<string>.None, share: true).Value;
        Assert.Equal([ids[1]], shared.State.RedMains[Repository].Sharers);
        Assert.Equal(ids[0], Assert.Single(shared.Nudges).TaskId);

        // Asking once more names the task that fixes its part, so the owner does not redo it.
        var rest = RepoWatch.TakeRedMain(shared.State, board, ids[0], Maybe<string>.None, share: true).Value;
        Assert.Empty(rest.Nudges);
        Assert.Contains($"Leave to task {ids[1].ToString()[..8]}", rest.Text);
    }

    // The fix task Deskbar starts owns the red main before it has a pull request there, and can still give parts back; a
    // merge the watch still follows is asked though no red run has put it on the waiting list yet (review findings).
    [Fact]
    public void AFixTaskWithoutAPullRequestAsksTheFollowedMerges()
    {
        var (board, ids) = Board(new PullRequestLink("AppifySheets", "Other", 1), Pr2);
        var state = OwnedRed(ids[0]) with { Following = [new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-5)) { Base = "main" }] };

        var asked = RepoWatch.TakeRedMain(state, board, ids[0], Maybe<string>.None, share: true).Value;

        Assert.Equal(ids[1], Assert.Single(asked.Nudges).TaskId);
        Assert.Equal([new StoodDown(ids[1], Pr2) { Merged = true }], asked.State.RedMains[Repository].Told);
    }

    // With --pr the owner asks only the named pull requests' tasks, waiting or not, asked before or not, and hears which
    // ones nobody can be asked about. Only the owner may name pull requests.
    [Fact]
    public void TheOwnerNamesThePullRequestsThatBrokeAPart()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var owned = OwnedRed(ids[0], new StoodDown(ids[1], Pr2) { Merged = true });
        var state = owned with
        {
            Seen = new Dictionary<string, PullRequestState> { [Pr3.Key] = PullRequestState.Merged },
            RedMains = new Dictionary<string, RedMain> { [Repository] = owned.RedMains[Repository] with { HandedBack = [ids[2]] } },
        };

        var asked = RepoWatch.TakeRedMain(state, board, ids[0], Maybe<string>.None, share: true, pulls: [3, 99]).Value;

        var nudge = Assert.Single(asked.Nudges);
        Assert.Equal(ids[2], nudge.TaskId);
        Assert.True(nudge.MainIsRed);
        Assert.Contains("has PR #99 merged there", asked.Text);

        // Not on the waiting list before, the asked task hears when main is green, as it was told.
        var green = Poll(asked.State, board, Open(Pr1, HeadChecks.Pending, GreenMain));
        Assert.Contains("Main is green again", Assert.Single(green.Nudges, n => n.TaskId == ids[2]).Text);

        // Its own pull request alone asks nobody.
        Assert.Empty(RepoWatch.TakeRedMain(state, board, ids[0], Maybe<string>.None, share: true, pulls: [1]).Value.Nudges);
        Assert.Contains("your task does not own it", RepoWatch.TakeRedMain(state, board, ids[1], Maybe<string>.None, share: true, pulls: [3]).Error);
    }

    // With no merge of another task on the red main, there is nobody to ask and the whole fix stays the owner's.
    [Fact]
    public void AnOwnerWithNobodyToAskKeepsTheWholeFix()
    {
        var (board, ids) = Board(Pr1);

        var asked = RepoWatch.TakeRedMain(OwnedRed(ids[0]), board, ids[0], Maybe<string>.None, share: true).Value;

        Assert.Empty(asked.Nudges);
        Assert.Contains("what nobody fixes yet stays yours", asked.Text);
    }

    // Sharing a red main nobody owns is taking it: someone must own the rest of the fix.
    [Fact]
    public void SharingARedMainNobodyOwnsTakesIt()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var unowned = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain));
        Assert.True(unowned.State.RedMains[Repository].Owner.HasNoValue);

        var shared = RepoWatch.TakeRedMain(unowned.State, board, ids[1], Maybe<string>.None, share: true).Value;

        Assert.Equal(ids[1], shared.State.RedMains[Repository].Owner.Value);
        Assert.Empty(shared.State.RedMains[Repository].Sharers);
        Assert.Contains("You own main's fix now", shared.Text);
    }

    // Sharing while the culprit is awaited (snoozed, report #70) keeps the culprit for the rest of the fix: the sharer
    // fixes its part only, and nobody is nudged while the culprit sleeps (review finding).
    [Fact]
    public void SharingWhileTheCulpritIsAwaitedKeepsTheCulprit()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var owned = OwnedRed(ids[0]);
        var awaited = owned with { RedMains = new Dictionary<string, RedMain> { [Repository] = owned.RedMains[Repository] with { Owner = Maybe<Guid>.None, Awaits = ids[0] } } };

        var shared = RepoWatch.TakeRedMain(awaited, board, ids[1], Maybe<string>.None, share: true).Value;

        var red = shared.State.RedMains[Repository];
        Assert.Equal(ids[0], red.Awaits.Value);
        Assert.True(red.Owner.HasNoValue);
        Assert.Equal([ids[1]], red.Sharers);
        Assert.Empty(shared.Nudges);
        Assert.Contains("You fix a part of main's red now", shared.Text);
    }

    // An owner that leaves flight hands the fix to a sharer before any waiting task: the sharer already works on main.
    [Fact]
    public void ASharerInheritsTheFixBeforeTheWaitingTasks()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var state = OwnedRed(ids[0], new StoodDown(ids[2], Pr3)) is var owned
            ? owned with { RedMains = new Dictionary<string, RedMain> { [Repository] = owned.RedMains[Repository] with { Sharers = [ids[1]] } } }
            : owned;
        var closed = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;

        var next = Poll(state, closed, Open(Pr3, HeadChecks.Pending, StillRed));

        var red = next.State.RedMains[Repository];
        Assert.Equal(ids[1], red.Owner.Value);
        Assert.Empty(red.Sharers);
        Assert.Contains("so you do now", Assert.Single(next.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // A merge followed from before the red may be in the run that went red (report #135); one followed only after main was
    // red landed on a red main, but its own run failed, and that may be a new failure of its own (task 60b2b3bd): each is
    // told how to take the fix, in its own words.
    [Fact]
    public void BothMergesBeforeAndAfterTheRedHearHowToTakeTheFix()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var running = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain));
        var owned = running.State with
        {
            RedMains = new Dictionary<string, RedMain> { [Repository] = running.State.RedMains[Repository] with { Owner = ids[0] } },
        };
        var run = new RunFacts("Build", "https://run/9", true, "failure");
        var before = new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-20)) { Base = "main" };
        var after = new FollowedMerge(ids[2], Pr3, "merge3", Now.AddMinutes(5)) { Base = "main" };

        var carried = Assert.Single(RepoWatch.Follow(owned with { Following = [before] }, before, [run], Now, board: board).Nudges).Text;
        Assert.Contains("The run may carry several merges", carried);
        Assert.Contains("task red-main take", carried);
        var onto = Assert.Single(RepoWatch.Follow(owned with { Following = [after] }, after, [run], Now, board: board).Nudges).Text;
        Assert.Contains("Your merge landed after main went red, but the run that is red now tested it", onto);
        Assert.Contains("task red-main take", onto);
        Assert.Contains("task red-main share", onto);
    }

    // The report's own shape (#135): a Build that aborts itself, so no follow ends red and only main's head reads failed.
    // The head merge owns the fix, told to check that its merge broke it; the earlier merge the run carried, still
    // followed, is told the run may carry it and how to take the fix, not that it merged onto a red main.
    [Fact]
    public void ASelfAbortingRunTellsTheMergeItCarriedHowToTakeTheFix()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var state = RepoWatchState.Empty with
        {
            Following = [new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-5)) { Base = "main" },
                new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-10)) { Base = "main" }],
        };

        var step = Poll(state, board,
            Merged(Pr1, Now.AddMinutes(-5), "merge1", ("build", CheckState.Failed)) with { ViewerDidAuthor = true },
            Merged(Pr2, Now.AddMinutes(-10), "merge2", ("build", CheckState.Other)) with { ViewerDidAuthor = true });

        Assert.Equal(ids[0], step.State.RedMains[Repository].Owner.Value);
        Assert.Contains("One run can carry several merges", Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text);
        var carried = Assert.Single(step.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains("Deskbar PR #2 merged just before main went red, so the run that went red may carry it", carried);
        Assert.DoesNotContain("merged onto that red", carried);
        Assert.Contains("task red-main take --session", carried);
    }

    // A first breaker whose task cannot own the fix (snoozed) gives way to the next merge of the run, which owns it.
    [Fact]
    public void ABreakerThatCannotOwnGivesWayToTheNext()
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;
        var first = new FollowedMerge(ids[0], Pr1, "merge1", Now.AddMinutes(-20)) { Base = "main" };
        var second = new FollowedMerge(ids[1], Pr2, "merge2", Now.AddMinutes(-25)) { Base = "main" };
        var run = new RunFacts("Build", "https://run/9", true, "failure");

        var one = RepoWatch.Follow(RepoWatchState.Empty with { Following = [first, second] }, first, [run], Now, board: board);
        var two = RepoWatch.Follow(one.State, second, [run], Now, board: board);
        Assert.Equal(ids[1], two.State.Breakers[$"{Repository}|main"].TaskId);

        var red = Poll(two.State, board, Open(Pr3, HeadChecks.Pending, RedMain));
        Assert.Equal(ids[1], red.State.RedMains[Repository].Owner.Value);
    }

    // --- THE GH ANSWER ---------------------------------------------------------------------------------------------------

    [Fact]
    public void QueryAsksForMainsHeadChecks() =>
        Assert.Contains("defaultBranchRef { name target { oid ... on Commit { statusCheckRollup { contexts(first: 50)", RepoWatch.Query([Pr1]));

    // The shape measured from GitHub on 2026-12-12 (main's head while its build ran), plus a failure, a cancel and a status.
    [Fact]
    public void ParsesMainsHeadOntoEveryFact()
    {
        const string json = """
            {"data":{"repository":{"p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null},
            "p2":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null},
            "defaultBranchRef":{"name":"main","target":{"oid":"72424ce4","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"plan","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/plan"},
            {"__typename":"CheckRun","name":"guard","status":"COMPLETED","conclusion":"SKIPPED","detailsUrl":"https://x/guard"},
            {"__typename":"CheckRun","name":"build","status":"IN_PROGRESS","conclusion":null,"detailsUrl":"https://x/build"},
            {"__typename":"CheckRun","name":"tests","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/tests"},
            {"__typename":"CheckRun","name":"old","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/old"},
            {"__typename":"StatusContext","context":"ci/legacy","state":"ERROR","targetUrl":"https://x/legacy"}]}}}}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr1, Pr2], json).Value;

        var main = facts[0].Main.Value;
        Assert.Equal(main, facts[1].Main.Value);
        Assert.Equal("main", main.Branch);
        Assert.Equal("72424ce4", main.Head);
        Assert.Equal(
            [CheckState.Passed, CheckState.Other, CheckState.Running, CheckState.Failed, CheckState.Other, CheckState.Failed],
            main.Checks.Select(c => c.State));
        Assert.Equal("https://x/tests", main.Checks[3].Url);
        Assert.Equal("ci/legacy", main.Checks[5].Name);
    }

    // An answer without defaultBranchRef (an older shape, an empty repository) has no main: nothing can be red.
    [Fact]
    public void AnAnswerWithoutMainHasNone()
    {
        const string json = """
            {"data":{"repository":{"p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null}}}}
            """;

        Assert.True(RepoWatch.ParseRepository([Pr1], json).Value.Single().Main.HasNoValue);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // THE MERGE THAT BROKE MAIN, READ FROM GITHUB (report #70, RepoWatch.RedMain.cs's Breaking)
    // ------------------------------------------------------------------------------------------------------------------

    // A merged pull request on main, its merge commit's checks, and when it merged.
    static PullFacts Merged(PullRequestLink link, DateTimeOffset at, string mergeCommit, params (string Name, CheckState State)[] checks) =>
        new PullFacts(link, PullRequestState.Merged, Mergeable.Unknown, "main", "base1", Maybe.From(mergeCommit))
        {
            HeadCommit = "head000001",
            Checks = HeadChecks.Failure,
            Main = RedMain,
            MergedAt = at,
            MergeChecks = checks.Select(c => new MainCheck(c.Name, $"https://x/{c.Name}", c.State)).ToValueList(),
        };

    // The report: main went red at a task's merge a day before Deskbar tracked red mains, so no follow named a breaker. The
    // first poll that sees main red gives the fix to the task whose merge failed the same check, not to the task whose
    // unrelated pull request happens to be failing; that one is told to wait for it.
    [Fact]
    public void TheTaskWhoseMergeFailedTheSameCheckOwnsTheFix()
    {
        var (board, ids) = Board(Pr1, Pr2);

        var step = Poll(RepoWatchState.Empty, board,
            Merged(Pr1, Now.AddHours(-17), "38f81c2aaa", ("plan", CheckState.Passed), ("build", CheckState.Failed)),
            Open(Pr2, HeadChecks.Failure, RedMain));

        var red = step.State.RedMains[Repository];
        Assert.Equal(ids[0], red.Owner.Value);
        Assert.Equal([new StoodDown(ids[1], Pr2)], red.Told);
        var owner = Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text;
        Assert.Contains("the run on your merge of Deskbar PR #1 (38f81c2) failed the same check, so you own its fix", owner);
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns its fix", Assert.Single(step.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // Report #80: after a restart the watch sees main red afresh. The task whose merge broke it already has its fix open off
    // main, opened after that merge and with its checks passed: it owns the fix and is not told again, and the other task
    // still hears who owns it. Checks still running or failed, or a pull request opened before the merge (the task's next
    // feature, say), and the owner is told as before (review finding: else nobody tells it that it owns main's fix).
    [Theory]
    [InlineData(HeadChecks.Success, 1, false)]
    [InlineData(HeadChecks.Pending, 1, true)]
    [InlineData(HeadChecks.Failure, 1, true)]
    [InlineData(HeadChecks.Success, -1, true)]
    public void ACulpritWithItsFixOpenIsNotToldAgain(HeadChecks fixChecks, int openedHoursAfterMerge, bool told)
    {
        var (made, ids) = Board(Pr1, Pr3);
        var board = made.AddPullRequest(ids[0], Pr2, Now).Value;
        var mergedAt = Now.AddHours(-17);

        var step = Poll(RepoWatchState.Empty, board,
            Merged(Pr1, mergedAt, "38f81c2aaa", ("plan", CheckState.Passed), ("build", CheckState.Failed)),
            Open(Pr2, fixChecks, RedMain) with { CreatedAt = mergedAt.AddHours(openedHoursAfterMerge) },
            Open(Pr3, HeadChecks.Failure, RedMain));

        Assert.Equal(ids[0], step.State.RedMains[Repository].Owner.Value);
        Assert.Equal(told, step.Nudges.Any(n => n.TaskId == ids[0]));
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns its fix", Assert.Single(step.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // Task 78a8fdf9: every Deskbar restart sees main red afresh. CRM2Alta.API's culprit task, asking the user which registry
    // should hold a missing image, heard "you own its fix" after each release. While its task asks, the owner nudge is held
    // on the red main (a restart holds it again), and it is sent once, the poll after the question is answered.
    [Fact]
    public void AnOwnerAskingTheUserHearsTheRedMainOnceTheQuestionIsAnswered()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var asking = board.Ask(ids[0], "Which registry should hold the 9.0-ocr image?", Now).Value;
        var merge = Merged(Pr1, Now.AddHours(-17), "38f81c2aaa", ("plan", CheckState.Passed), ("build", CheckState.Failed));

        var first = Poll(RepoWatchState.Empty, asking, merge, Open(Pr2, HeadChecks.Failure, RedMain));
        Assert.Equal(ids[0], first.State.RedMains[Repository].Owner.Value);
        Assert.DoesNotContain(first.Nudges, n => n.TaskId == ids[0]);
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns its fix", Assert.Single(first.Nudges, n => n.TaskId == ids[1]).Text);

        // A restart (the watch's memory gone) while still asking holds it again.
        var restarted = Poll(RepoWatchState.Empty, asking, merge, Open(Pr2, HeadChecks.Failure, RedMain));
        Assert.DoesNotContain(restarted.Nudges, n => n.TaskId == ids[0]);

        var stillAsking = Poll(restarted.State, asking, merge, Open(Pr2, HeadChecks.Failure, RedMain));
        Assert.Empty(stillAsking.Nudges);

        var answered = Poll(stillAsking.State, board, merge, Open(Pr2, HeadChecks.Failure, RedMain));
        Assert.Contains("the run on your merge of Deskbar PR #1 (38f81c2) failed the same check, so you own its fix", Assert.Single(answered.Nudges).Text);
        Assert.True(answered.State.RedMains[Repository].Held.HasNoValue);

        Assert.Empty(Poll(answered.State, board, merge, Open(Pr2, HeadChecks.Failure, RedMain)).Nudges);
    }

    // A held nudge is dropped when main turns green before the answer: the owner hears only that main is green again.
    [Fact]
    public void AHeldOwnerNudgeIsDroppedWhenMainIsGreen()
    {
        var (board, ids) = Board(Pr1);
        var asking = board.Ask(ids[0], "Which registry?", Now).Value;
        var merge = Merged(Pr1, Now.AddHours(-17), "38f81c2aaa", ("build", CheckState.Failed));

        var first = Poll(RepoWatchState.Empty, asking, merge);
        Assert.Empty(first.Nudges);
        Assert.True(first.State.RedMains[Repository].Held.HasValue);

        var green = Poll(first.State, asking, merge with { Main = GreenMain });
        Assert.False(green.State.RedMains.ContainsKey(Repository));
        Assert.All(green.Nudges, n => Assert.DoesNotContain("you own its fix", n.Text));
    }

    // A colleague's pull request recorded on the culprit's task is no fix of its own (ViewerDidAuthor false): told as before.
    [Fact]
    public void AColleaguesOpenPullRequestDoesNotHoldTheOwnersNudge()
    {
        var (made, ids) = Board(Pr1);
        var board = made.AddPullRequest(ids[0], Pr2, Now).Value;

        var step = Poll(RepoWatchState.Empty, board,
            Merged(Pr1, Now.AddHours(-17), "38f81c2aaa", ("plan", CheckState.Passed), ("build", CheckState.Failed)),
            Open(Pr2, HeadChecks.Success, RedMain) with { CreatedAt = Now.AddHours(-1), ViewerDidAuthor = false });

        Assert.Contains("so you own its fix", Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text);
    }

    // The pull request's createdAt is asked for and read (report #80).
    [Fact]
    public void ParsesWhenAPullRequestWasOpened()
    {
        Assert.Contains("createdAt mergedAt", RepoWatch.Query([Pr1]));
        const string json = """
            {"data":{"repository":{"p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"createdAt":"2026-12-12T19:40:00Z","mergeCommit":null}}}}
            """;

        Assert.Equal(new DateTimeOffset(2026, 12, 12, 19, 40, 0, TimeSpan.Zero), RepoWatch.ParseRepository([Pr1], json).Value.Single().CreatedAt);
    }

    // Two tracked merges failed the same check: the earlier one broke main, the later only merged onto a red main.
    [Fact]
    public void TheEarliestFailedMergeOwnsTheFix()
    {
        var (board, ids) = Board(Pr1, Pr3);

        var step = Poll(RepoWatchState.Empty, board,
            Merged(Pr3, Now.AddHours(-2), "545bf16aaa", ("build", CheckState.Failed)),
            Merged(Pr1, Now.AddHours(-17), "38f81c2aaa", ("build", CheckState.Failed)));

        Assert.Equal(ids[0], step.State.RedMains[Repository].Owner.Value);
        Assert.Contains("Deskbar PR #1 (38f81c2)", Assert.Single(step.Nudges).Text);
    }

    // A failed merge followed by a merge that passed the same check is not today's red (main was green after it), and
    // neither is a merge older than a week, nor one that failed a different check: the fix falls back to the failing task.
    [Theory]
    [InlineData("green-after")]
    [InlineData("too-old")]
    [InlineData("other-check")]
    public void AMergeThatCannotHaveBrokenMainDoesNotOwnIt(string why)
    {
        var (board, ids) = Board(Pr1, Pr2, Pr3);
        var failedMerge = why switch
        {
            "too-old" => Merged(Pr1, Now.AddDays(-8), "1111111aaa", ("build", CheckState.Failed)),
            "other-check" => Merged(Pr1, Now.AddHours(-3), "1111111aaa", ("build", CheckState.Passed), ("lint", CheckState.Failed)),
            _ => Merged(Pr1, Now.AddHours(-3), "1111111aaa", ("build", CheckState.Failed)),
        };
        var laterMerge = Merged(Pr3, Now.AddHours(-1), "3333333aaa", ("build", why == "green-after" ? CheckState.Passed : CheckState.Other));

        var step = Poll(RepoWatchState.Empty, board, failedMerge, Open(Pr2, HeadChecks.Failure, RedMain), laterMerge);

        Assert.Equal(ids[1], step.State.RedMains[Repository].Owner.Value);
        Assert.Contains("no task owned its fix yet, so you do", Assert.Single(step.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // A culprit snoozed when main goes red is waited for (review finding): the failing task is told to leave main's
    // failure to it and does not take the fix, not even when its checks fail again; the poll after the snooze ends hands
    // the fix to the culprit.
    [Fact]
    public void ASnoozedCulpritIsAwaitedAndTakesTheFixWhenItWakes()
    {
        var (board, ids) = Board(Pr1, Pr2);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;
        var merge = Merged(Pr1, Now.AddHours(-17), "38f81c2aaa", ("build", CheckState.Failed));

        var first = Poll(RepoWatchState.Empty, board, merge, Open(Pr2, HeadChecks.Failure, RedMain));

        var red = first.State.RedMains[Repository];
        Assert.True(red.Owner.HasNoValue);
        Assert.Equal(ids[0], red.Awaits.Value);
        var wait = Assert.Single(first.Nudges).Text;
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns its fix", wait);

        var pushed = Poll(first.State, board, merge, Open(Pr2, HeadChecks.Pending, RedMain, head: "head000002"));
        var failedAgain = Poll(pushed.State, board, merge, Open(Pr2, HeadChecks.Failure, RedMain, head: "head000002"));
        Assert.True(failedAgain.State.RedMains[Repository].Owner.HasNoValue);
        Assert.Contains("owns that fix", Assert.Single(failedAgain.Nudges).Text);

        var woken = Poll(failedAgain.State, board.Wake(ids[0], Now).Value, merge, Open(Pr2, HeadChecks.Failure, RedMain, head: "head000002"));

        Assert.Equal(ids[0], woken.State.RedMains[Repository].Owner.Value);
        Assert.True(woken.State.RedMains[Repository].Awaits.HasNoValue);
        Assert.Contains("the run on your merge of Deskbar PR #1 (38f81c2) failed the same check", Assert.Single(woken.Nudges, n => n.TaskId == ids[0]).Text);
    }

    // Main red on two checks, the culprit's merge passed one and failed the other (review finding): passing one red check
    // is not a green main, so it still owns the fix.
    [Fact]
    public void AMergeThatPassedOneRedCheckButFailedAnotherIsStillTheCulprit()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var twoRed = MainAt("bad0000002", ("build", CheckState.Failed), ("publish", CheckState.Failed));

        var step = Poll(RepoWatchState.Empty, board,
            Merged(Pr1, Now.AddHours(-3), "1111111aaa", ("build", CheckState.Passed), ("publish", CheckState.Failed)) with { Main = twoRed },
            Open(Pr2, HeadChecks.Failure, twoRed));

        Assert.Equal(ids[0], step.State.RedMains[Repository].Owner.Value);
    }

    // The query asks each pull request for when it merged and its merge commit's checks; a merged answer carries them, an
    // open one (whose mergeCommit GitHub nulls) carries none.
    [Fact]
    public void ParsesAMergedPullRequestsMergeChecks()
    {
        Assert.Contains("mergedAt mergeCommit { oid statusCheckRollup { contexts(first: 50)", RepoWatch.Query([Pr1]));
        const string json = """
            {"data":{"repository":{"p1":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},
            "mergedAt":"2026-12-11T14:08:47Z","mergeCommit":{"oid":"38f81c2","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"build","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/build"}]}}}},
            "p2":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergedAt":null,"mergeCommit":null}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr1, Pr2], json).Value;

        Assert.Equal(new DateTimeOffset(2026, 12, 11, 14, 8, 47, TimeSpan.Zero), facts[0].MergedAt);
        Assert.Equal([new MainCheck("build", "https://x/build", CheckState.Failed)], facts[0].MergeChecks);
        Assert.Null(facts[1].MergedAt);
        Assert.Empty(facts[1].MergeChecks);
    }

    // --- A RUN THAT ABORTS ITSELF (task 3a29edc2, report #85) -------------------------------------------------------------

    [Fact]
    public void QueryAsksForStepsOnMainsLastCommitsOnly()
    {
        var query = RepoWatch.Query([Pr1]);
        Assert.Contains("defaultBranchRef { name target { oid ... on Commit { statusCheckRollup { contexts(first: 50) { nodes { __typename "
            + "... on CheckRun { name status conclusion detailsUrl checkSuite { workflowRun { event } } steps(first: 50) { nodes { conclusion } } }", query);
        // The commits below the head (task b2b6e226), at the size measured to keep the query at 1 point.
        Assert.Contains("history(first: 4) { nodes { oid statusCheckRollup { contexts(first: 15) { nodes { __typename "
            + "... on CheckRun { name status conclusion detailsUrl checkSuite { workflowRun { event } } steps(first: 50) { nodes { conclusion } } }", query);
        // Two steps connections only, main's head and its history: the merge commits' checks do not ask for steps (GraphQL
        // cost 1 to 8, measured).
        Assert.Equal(2, query.Split("steps(").Length - 1);
    }

    // The shape measured on personalized-health's run 49083336923 (2026-12-13): the tests job CANCELLED with its Test step
    // FAILURE, so main is red; Release and Stacks pull request CANCELLED with no failed step, as a concurrency cancel is,
    // stay not red.
    [Fact]
    public void ACancelledCheckWithAFailedStepIsRed()
    {
        const string json = """
            {"data":{"repository":{"p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null},
            "defaultBranchRef":{"name":"main","target":{"oid":"cff397a2","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"Changes","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/changes","steps":{"nodes":[{"conclusion":"SUCCESS"}]}},
            {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/tests","steps":{"nodes":[{"conclusion":"SUCCESS"},{"conclusion":"FAILURE"},{"conclusion":"SUCCESS"}]}},
            {"__typename":"CheckRun","name":"Release","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/release","steps":{"nodes":[{"conclusion":"SUCCESS"},{"conclusion":"CANCELLED"}]}},
            {"__typename":"CheckRun","name":"Stacks pull request","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/stacks","steps":{"nodes":[]}}]}}}}}}}
            """;

        var main = RepoWatch.ParseRepository([Pr1], json).Value.Single().Main.Value;

        Assert.Equal([CheckState.Passed, CheckState.Failed, CheckState.Other, CheckState.Other], main.Checks.Select(c => c.State));
        Assert.Equal("https://x/tests", main.Checks[1].Url);
    }

    // A merged pull request whose merge commit is main's head takes main's step-aware checks, so Breaking finds the merge
    // that broke main although its own (stepless) checks say only cancelled; another merge keeps its own checks.
    [Fact]
    public void AMergeOnMainsHeadTakesMainsChecks()
    {
        const string json = """
            {"data":{"repository":{"p1":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},
            "mergedAt":"2026-12-13T08:00:00Z","mergeCommit":{"oid":"cff397a2","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/tests"}]}}}},
            "p2":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},
            "mergedAt":"2026-12-13T07:00:00Z","mergeCommit":{"oid":"older","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/old"}]}}}},
            "defaultBranchRef":{"name":"main","target":{"oid":"cff397a2","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/tests","steps":{"nodes":[{"conclusion":"FAILURE"}]}}]}}}}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr1, Pr2], json).Value;

        Assert.Equal([new MainCheck("tests / Tests", "https://x/tests", CheckState.Failed)], facts[0].MergeChecks);
        Assert.Equal([new MainCheck("tests / Tests", "https://x/old", CheckState.Passed)], facts[1].MergeChecks);
    }

    // --- A PULL REQUEST'S OWN RUN IS NOT MAIN'S (Deskbar-reports #192) ----------------------------------------------------

    // personalized-health on 2026-12-22 at 10:59Z: #2142 merged while its "Pull request tests" run still went, and its merge
    // commit was its own head, 7035fc8f, so the run's checks sit on main's history. The run failed after main's Build on
    // 33d75222, the commit above, was green. "Tests passed" is a job of the pull request workflow alone, so no Build of
    // main ever covers it. The push run's own checks on 7035fc8f were cancelled by the newer merge.
    const string FailedPullRequestRunBelowAGreenBuild = """
        {"data":{"repository":{
        "p1":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"33d75222"}},
        "createdAt":"2026-12-22T10:30:00Z","mergedAt":"2026-12-22T10:43:00Z","mergeCommit":{"oid":"7035fc8f","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Tests passed","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/pr-gate","checkSuite":{"workflowRun":{"event":"pull_request"}}}]}}}},
        "defaultBranchRef":{"name":"main","target":{"oid":"33d75222",
        "statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/build","checkSuite":{"workflowRun":{"event":"push"}},"steps":{"nodes":[]}}]}},
        "history":{"nodes":[
        {"oid":"33d75222","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/build","checkSuite":{"workflowRun":{"event":"push"}},"steps":{"nodes":[]}}]}}},
        {"oid":"7035fc8f","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Release","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/release","checkSuite":{"workflowRun":{"event":"push"}},"steps":{"nodes":[]}},
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/pr-tests","checkSuite":{"workflowRun":{"event":"pull_request"}},"steps":{"nodes":[{"conclusion":"FAILURE"}]}},
        {"__typename":"CheckRun","name":"Tests passed","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/pr-gate","checkSuite":{"workflowRun":{"event":"pull_request"}},"steps":{"nodes":[{"conclusion":"FAILURE"}]}}]}}}]}}}}}}
        """;

    [Fact]
    public void AFailedPullRequestRunOnAMergedCommitIsNotARedMain()
    {
        var (board, _) = Board(Pr1);
        var facts = RepoWatch.ParseRepository([Pr1], FailedPullRequestRunBelowAGreenBuild).Value;

        var step = RepoWatch.Poll(RepoWatchState.Empty, board, Repository, facts, new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.Zero));

        // Neither main nor the merge itself carries the pull request's checks; main's own runs stay.
        Assert.Equal(["tests / Tests (L6.2)", "Release"], facts[0].Main.Value.Checks.Select(c => c.Name));
        Assert.DoesNotContain(facts[0].MergeChecks, c => c.State == CheckState.Failed);
        Assert.False(step.State.RedMains.ContainsKey(Repository));
        Assert.DoesNotContain(step.Nudges, n => n.Text.Contains("red"));
    }

    // The same failure from a run of main's own (a push), or from a check no workflow made (workflowRun null, a bot's),
    // still counts: only the pull request's runs are left out.
    [Theory]
    [InlineData("""{"workflowRun":{"event":"push"}}""")]
    [InlineData("""{"workflowRun":{"event":"merge_group"}}""")]
    [InlineData("""{"workflowRun":null}""")]
    public void AFailureNotFromAPullRequestRunStillMakesMainRed(string suite)
    {
        var (board, _) = Board(Pr1);
        var facts = RepoWatch.ParseRepository([Pr1],
            FailedPullRequestRunBelowAGreenBuild.Replace("""{"workflowRun":{"event":"pull_request"}}""", suite)).Value;

        var step = RepoWatch.Poll(RepoWatchState.Empty, board, Repository, facts, new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.Zero));

        Assert.Equal(["Tests passed"], step.State.RedMains[Repository].Checks);
    }

    // --- A HEAD THAT DID NOT RUN THE BUILD (task b2b6e226) -------------------------------------------------------------

    // personalized-health on 2026-12-18 (shapes cut down from the answer for 6d89721f and 48b489f6): main's head is a
    // rules-only merge, #1752, that ran no Build, only "Prune staged images"; the commit below it, the owner's fix #1749,
    // has the tests job that aborted itself after its Test step failed.
    const string DocsOnlyHeadOnARedBuild = """
        {"data":{"repository":{
        "p1":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"6d89721f"}},
        "createdAt":"2026-12-18T07:59:44Z","mergedAt":"2026-12-18T08:37:58Z","mergeCommit":{"oid":"48b489f6","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/tests"}]}}}},
        "p2":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"6d89721f"}},
        "createdAt":"2026-12-18T08:30:00Z","mergedAt":"2026-12-18T08:38:01Z","mergeCommit":{"oid":"6d89721f","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Prune staged images","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/prune"}]}}}},
        "defaultBranchRef":{"name":"main","target":{"oid":"6d89721f",
        "statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Prune staged images","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/prune","steps":{"nodes":[{"conclusion":"SUCCESS"}]}}]}},
        "history":{"nodes":[
        {"oid":"6d89721f","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Prune staged images","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/prune","steps":{"nodes":[{"conclusion":"SUCCESS"}]}}]}}},
        {"oid":"48b489f6","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Changes","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/changes","steps":{"nodes":[{"conclusion":"SUCCESS"}]}},
        {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/tests","steps":{"nodes":[{"conclusion":"SUCCESS"},{"conclusion":"FAILURE"}]}}]}}},
        {"oid":"df5d47b8","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"Changes","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/older-changes","steps":{"nodes":[{"conclusion":"SUCCESS"}]}},
        {"__typename":"CheckRun","name":"tests / Tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/older-tests","steps":{"nodes":[{"conclusion":"FAILURE"}]}}]}}},
        {"oid":"7ed7bd6b","statusCheckRollup":null}]}}}}}}
        """;

    // A check the head did not run is the nearest commit's below it that ran it: main is red, on the newer run's job, and
    // the head's own checks come first. Each merge keeps its own commit's checks: the docs-only head is not red, the fix's
    // merge commit is, read with its steps.
    [Fact]
    public void ACheckTheHeadDidNotRunComesFromTheCommitBelow()
    {
        var facts = RepoWatch.ParseRepository([Pr1, Pr2], DocsOnlyHeadOnARedBuild).Value;
        var main = facts[0].Main.Value;

        Assert.Equal("6d89721f", main.Head);
        Assert.Equal(
            [
                new MainCheck("Prune staged images", "https://x/prune", CheckState.Passed),
                new MainCheck("Changes", "https://x/changes", CheckState.Passed) { Commit = "48b489f6" },
                new MainCheck("tests / Tests", "https://x/tests", CheckState.Failed) { Commit = "48b489f6" },
            ],
            main.Checks);
        Assert.Equal(["6d89721f", "48b489f6", "df5d47b8", "7ed7bd6b"], main.Recent.Select(c => c.Oid));
        Assert.Equal([new MainCheck("tests / Tests", "https://x/tests", CheckState.Failed)], facts[0].MergeChecks.Where(c => c.Name == "tests / Tests"));
        Assert.Equal([new MainCheck("Prune staged images", "https://x/prune", CheckState.Passed)], facts[1].MergeChecks);
    }

    // The case itself: main red since an earlier run, owned by the task whose fix (#1749 here Pr1) then merged, with a
    // docs-only merge on top. The poll now sees the fix's run fail and tells the owner at once that main is still red after
    // its fix, instead of waiting for the next Build (74 minutes on 2026-12-18).
    [Fact]
    public void TheOwnerHearsMainIsStillRedWhenADocsOnlyMergeSitsOnItsFix()
    {
        var (board, ids) = Board(Pr1);
        var facts = RepoWatch.ParseRepository([Pr1], DocsOnlyHeadOnARedBuild).Value;
        var state = RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = new DateTimeOffset(2026, 12, 18, 8, 46, 0, TimeSpan.Zero) },
            RedMains = new Dictionary<string, RedMain>
            {
                [Repository] = new RedMain("main", "df5d47b8", ["tests / Tests"], "https://x/older-tests",
                    new DateTimeOffset(2026, 12, 18, 7, 56, 26, TimeSpan.Zero)) { Head = "df5d47b8", Owner = ids[0] },
            },
        };

        var step = RepoWatch.Poll(state, board, Repository, facts, new DateTimeOffset(2026, 12, 18, 8, 47, 0, TimeSpan.Zero));

        var text = Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text;
        Assert.Contains("Main is still red after your fix: Deskbar PR #1 merged into main", text);
        Assert.Contains("https://x/tests", text);
        // The commit whose run failed, not the docs-only head that ran nothing (review: the texts and the stale red's
        // same-head test read it).
        Assert.Contains("on 48b489f, which carries it", text);
        Assert.Equal("48b489f6", step.State.RedMains[Repository].Head);
        Assert.Equal([Pr1.Key], step.State.RedMains[Repository].Landed);
    }

    // Review of task b2b6e226: the owner's fix is main's head but its own Build has not run (not registered yet, or the fix
    // touches nothing the Build runs on), so main borrows the OLD red run from below. That run did not test the fix, so
    // the owner is not told its fix failed, and the fix is not spent on Landed.
    [Fact]
    public void AFixWhoseOwnBuildHasNotRunIsNotStillRed()
    {
        var (board, ids) = Board(Pr1);
        // The fix's merge commit is the head, 6d89721f, which ran no Build; the red run below it is the older red's.
        var fixOnTop = RepoWatch.ParseRepository([Pr1], DocsOnlyHeadOnARedBuild
            .Replace("\"mergeCommit\":{\"oid\":\"48b489f6\"", "\"mergeCommit\":{\"oid\":\"6d89721f\"")
            .Replace("\"oid\":\"48b489f6\"", "\"oid\":\"48b489f6x\"")).Value;
        var state = RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = new DateTimeOffset(2026, 12, 18, 8, 46, 0, TimeSpan.Zero) },
            RedMains = new Dictionary<string, RedMain>
            {
                [Repository] = new RedMain("main", "48b489f6x", ["tests / Tests"], "https://x/tests",
                    new DateTimeOffset(2026, 12, 18, 7, 56, 26, TimeSpan.Zero)) { Head = "48b489f6x", Owner = ids[0] },
            },
        };

        var step = RepoWatch.Poll(state, board, Repository, fixOnTop, new DateTimeOffset(2026, 12, 18, 8, 47, 0, TimeSpan.Zero));

        Assert.DoesNotContain(step.Nudges, n => n.TaskId == ids[0]);
        Assert.Empty(step.State.RedMains[Repository].Landed);
    }

    // Review of task b2b6e226: a red main seen again after a restart (no LastSuccess, so not fresh), where a docs-only
    // merge landed on the red run meanwhile, is the same red: its failing run is still the one it was saved at, so it is
    // carried, not started afresh with the owner told again (report #80).
    [Fact]
    public void ADocsOnlyMergeOnASavedRedIsNotARedAfresh()
    {
        var (board, ids) = Board(Pr1);
        var facts = RepoWatch.ParseRepository([Pr1], DocsOnlyHeadOnARedBuild).Value;
        var state = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain>
            {
                [Repository] = new RedMain("main", "48b489f6", ["tests / Tests"], "https://x/tests",
                    new DateTimeOffset(2026, 12, 18, 8, 47, 0, TimeSpan.Zero)) { Head = "48b489f6", Owner = ids[0], Landed = [Pr1.Key] },
            },
        };

        var step = RepoWatch.Poll(state, board, Repository, facts, new DateTimeOffset(2026, 12, 18, 9, 30, 0, TimeSpan.Zero));

        Assert.Empty(step.Nudges);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 8, 47, 0, TimeSpan.Zero), step.State.RedMains[Repository].At);
        Assert.Equal(ids[0], step.State.RedMains[Repository].Owner.Value);
    }

    // And the same answer without history (an older shape, or MainFacts made by hand) reads only the head, as before.
    [Fact]
    public void AnAnswerWithoutHistoryReadsTheHeadAlone()
    {
        var main = RepoWatch.ParseRepository([Pr1, Pr2], DocsOnlyHeadOnARedBuild.Replace("\"history\"", "\"unasked\"")).Value[0].Main.Value;

        Assert.Equal([new MainCheck("Prune staged images", "https://x/prune", CheckState.Passed)], main.Checks);
        Assert.Equal(["6d89721f"], main.Recent.Select(c => c.Oid));
    }

    // A merge that landed after main was already seen red did not break it (task 3a29edc2's review): with a run that aborts
    // itself, only main's head reads red, so once a later merge sits on top it fails the same check and would otherwise be
    // named the culprit when the poll looks for an owner again. Nobody owns the fix here, and nobody is made to.
    [Fact]
    public void AMergeAfterMainWentRedIsNotTheCulprit()
    {
        var (board, ids) = Board(Pr2, Pr3);
        var first = Poll(RepoWatchState.Empty, board, Open(Pr2, HeadChecks.Pending, RedMain));
        Assert.True(first.State.RedMains[Repository].Owner.HasNoValue);

        var later = Now.AddMinutes(20);
        var step = RepoWatch.Poll(first.State, board, Repository,
            [Open(Pr2, HeadChecks.Pending, RedMain), Merged(Pr3, Now.AddMinutes(10), "3333333aaa", ("build", CheckState.Failed))], later);

        Assert.True(step.State.RedMains[Repository].Owner.HasNoValue);
        Assert.DoesNotContain(step.Nudges, n => n.TaskId == ids[1]);
        // Nor a poll later (review finding): with nobody owning the fix, its merge is not put on the waiting list, from
        // which the heir rule would hand it the fix.
        var next = RepoWatch.Poll(step.State, board, Repository,
            [Open(Pr2, HeadChecks.Pending, RedMain), Merged(Pr3, Now.AddMinutes(10), "3333333aaa", ("build", CheckState.Failed))], later.AddMinutes(1));
        Assert.True(next.State.RedMains[Repository].Owner.HasNoValue);
        Assert.DoesNotContain(next.Nudges, n => n.TaskId == ids[1]);
    }

    // A red main restored with its owner, as on personalized-health on 2026-12-15 (red since 10:45Z, owned by one task).
    static RepoWatchState OwnedRed(Guid owner, params StoodDown[] told) =>
        RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now.AddMinutes(-1) },
            RedMains = new Dictionary<string, RedMain>
            {
                [Repository] = new RedMain("main", "bad0000001", ["build"], "https://run/1", Now.AddHours(-6))
                {
                    Head = "bad0000001", Owner = owner, Told = [.. told],
                },
            },
        };

    static readonly MainFacts StillRed = MainAt("bad0000009", ("plan", CheckState.Passed), ("build", CheckState.Failed));

    // Report #122: the owner's fix merged, and the build that carries it is red again on other tests. The owner hears it
    // once (not every poll after), keeps the fix, and is asked to compare the failures and fix what still fails.
    [Fact]
    public void TheOwnerHearsOnceThatMainIsStillRedAfterItsFix()
    {
        var (board, ids) = Board(Pr1);
        var fix = Merged(Pr1, Now.AddMinutes(-30), "fix0000001", ("build", CheckState.Other)) with { Main = StillRed, CreatedAt = Now.AddHours(-1) };

        var step = Poll(OwnedRed(ids[0]), board, fix);

        var text = Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text;
        Assert.Contains("Main is still red after your fix: Deskbar PR #1 merged into main, and the run on bad0000, which carries it, failed", text);
        Assert.Contains("You still own main's fix", text);
        Assert.Contains("status line", text);
        var red = step.State.RedMains[Repository];
        Assert.Equal(ids[0], red.Owner.Value);
        Assert.Equal([Pr1.Key], red.Landed);
        Assert.Empty(Poll(step.State, board, fix).Nudges);
        // The owner's news skips a full usage pace (task b2b6e226); nothing else in this poll does.
        Assert.True(Assert.Single(step.Nudges, n => n.TaskId == ids[0]).MainIsRed);
    }

    // Not a fix: a merge from before main went red, or a pull request somebody else opened. And a fix whose run is still
    // going (nothing failed on main's head yet) says nothing until it is red or green.
    [Theory]
    [InlineData("before")]
    [InlineData("colleague")]
    [InlineData("running")]
    [InlineData("opened before")]
    public void OnlyTheOwnersOwnMergeAfterTheRedOnARedHeadIsAFixThatLanded(string why)
    {
        var (board, ids) = Board(Pr1);
        var running = MainAt("fix0000001", ("plan", CheckState.Passed), ("build", CheckState.Running));
        var fix = Merged(Pr1, why == "before" ? Now.AddHours(-7) : Now.AddMinutes(-30), "fix0000001", ("build", CheckState.Other)) with
        {
            Main = why == "running" ? running : StillRed,
            ViewerDidAuthor = why != "colleague",
            CreatedAt = why == "opened before" ? Now.AddHours(-8) : Now.AddHours(-1),
        };

        var step = Poll(OwnedRed(ids[0]), board, fix);

        Assert.DoesNotContain(step.Nudges, n => n.TaskId == ids[0]);
        Assert.Empty(step.State.RedMains[Repository].Landed);
    }

    // An owner asking the user keeps the news until the question is answered (task 78a8fdf9's rule, kept).
    [Fact]
    public void AnAskingOwnerHearsItsFixLandedOnceTheQuestionIsAnswered()
    {
        var (board, ids) = Board(Pr1);
        var asking = board.Ask(ids[0], "Merge it?", Now).Value;
        var fix = Merged(Pr1, Now.AddMinutes(-30), "fix0000001") with { Main = StillRed, CreatedAt = Now.AddHours(-1) };

        var held = Poll(OwnedRed(ids[0]), asking, fix);
        Assert.Empty(held.Nudges);

        var answered = Poll(held.State, board, fix);
        Assert.Contains("Main is still red after your fix", Assert.Single(answered.Nudges).Text);
        Assert.Empty(Poll(answered.State, board, fix).Nudges);
    }

    // Report #123: a task whose merge landed on the red main is told its release waits for the green, once, and goes on the
    // waiting list as a merged waiter, so the green tells it to carry on after its merge.
    [Fact]
    public void AMergeOnTheRedMainHearsItsReleaseWaitsAndThenTheGreen()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var merge = Merged(Pr2, Now.AddHours(-2), "merge00002", ("build", CheckState.Other)) with { Main = StillRed };

        var red = Poll(OwnedRed(ids[0]), board, merge);

        var text = Assert.Single(red.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains($"task {ids[0].ToString()[..8]} \"Task for 1\" owns its fix", text);
        Assert.Contains("Deskbar PR #2 merged onto that red main, and the run that is red now carries it, so its release waits until main is green again", text);
        Assert.Contains(new StoodDown(ids[1], Pr2) { Merged = true }, red.State.RedMains[Repository].Told);
        Assert.Empty(Poll(red.State, board, merge).Nudges);

        var green = Poll(red.State, board, merge with { Main = GreenMain });
        Assert.Contains("Deskbar PR #2 is merged, so the green main carries it", Assert.Single(green.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // Task 60b2b3bd: personalized-health's main was red, owned by one task, when a burst of merges landed; the run that
    // carried them failed on a new test that one of them broke (PR 1781's enum). A merge onto the red main hears nothing
    // while main's head still builds, since no red run has tested it yet; once main's head is red, it hears that the run
    // tests it, how to compare, and how to take or share the fix. Once, and it still waits for the green.
    [Fact]
    public void AMergeOntoTheRedMainIsAskedToCheckOnceARedRunTestedIt()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var building = MainAt("merge00002", ("plan", CheckState.Passed), ("build", CheckState.Running));
        var merge = Merged(Pr2, Now.AddMinutes(-4), "merge00002", ("build", CheckState.Running)) with { Main = building, ViewerDidAuthor = true };

        var waiting = Poll(OwnedRed(ids[0]), board, merge);

        Assert.DoesNotContain(waiting.Nudges, n => n.TaskId == ids[1]);
        Assert.Empty(waiting.State.RedMains[Repository].Told);

        var redAgain = merge with { Main = MainAt("merge00002", ("plan", CheckState.Passed), ("build", CheckState.Failed)) };
        var red = Poll(waiting.State, board, redAgain);

        var text = Assert.Single(red.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains("Deskbar PR #2 merged onto that red main, and the run that is red now carries it", text);
        Assert.Contains("what fails may have changed since main first went red at bad0000", text);
        Assert.Contains("task red-main take --session", text);
        Assert.Contains("task red-main share --session", text);
        Assert.Contains(new StoodDown(ids[1], Pr2) { Merged = true }, red.State.RedMains[Repository].Told);
        Assert.Equal(ids[0], red.State.RedMains[Repository].Owner.Value);
        Assert.Empty(Poll(red.State, board, redAgain).Nudges);
    }

    // Review finding: a head that never runs the red check again (a docs-only merge last in a burst skips the build) must
    // not leave a merge onto the red main untold. After OntoWait it hears that its release waits, without the hint, since
    // no red run is known to have tested it.
    [Theory]
    [InlineData(10, false)]
    [InlineData(40, true)]
    public void AMergeOntoTheRedMainIsToldAnywayOnceItWaitedLongEnough(int minutesAgo, bool told)
    {
        var (board, ids) = Board(Pr1, Pr2);
        var skipped = MainAt("docs000001", ("plan", CheckState.Passed));
        var merge = Merged(Pr2, Now.AddMinutes(-minutesAgo), "merge00002", ("build", CheckState.Other)) with { Main = skipped };

        var step = Poll(OwnedRed(ids[0]), board, merge);

        Assert.Equal(told, step.Nudges.Any(n => n.TaskId == ids[1]));
        if (!told) return;
        var text = Assert.Single(step.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains("Deskbar PR #2 merged onto that red main, so its release waits until main is green again", text);
        Assert.DoesNotContain("Your merge landed after main went red", text);
    }

    // The owner's "still red after your fix" no longer tells it to fix what another merge broke (task 60b2b3bd): a merge
    // onto the red main is told how to take its own break, and the owner leaves it to that task once it does.
    [Fact]
    public void TheOwnerStillRedAfterItsFixLeavesANewBreakToTheMergeThatCausedIt()
    {
        var (board, ids) = Board(Pr1);
        var fix = Merged(Pr1, Now.AddMinutes(-30), "fix0000001", ("build", CheckState.Other)) with { Main = StillRed, CreatedAt = Now.AddHours(-1) };

        var text = Assert.Single(Poll(OwnedRed(ids[0]), board, fix).Nudges, n => n.TaskId == ids[0]).Text;

        Assert.DoesNotContain("even when another merge caused it", text);
        Assert.Contains("its task is told how to take it (task red-main take)", text);
    }

    // A merge from before main went red whose runs the watch still follows waits too; one it no longer follows does not
    // (its runs finished before main went red, so its release did not wait on this red).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFollowedMergeFromBeforeTheRedWaitsToo(bool followed)
    {
        var (board, ids) = Board(Pr1, Pr3);
        var merge = Merged(Pr3, Now.AddHours(-7), "merge00003") with { Main = StillRed };
        var state = OwnedRed(ids[0]) with
        {
            Following = followed ? [new FollowedMerge(ids[1], Pr3, "merge00003", Now.AddHours(-7)) { Base = "main" }] : [],
        };

        var step = Poll(state, board, merge);

        Assert.Equal(followed, step.Nudges.Any(n => n.TaskId == ids[1] && n.Text.Contains("its release waits")));
    }

    // Review finding: a waiter told about its open pull request, which then merges onto the red main, is asked once to check
    // whether its merge broke what fails now (task 60b2b3bd: it was only told to compare its pull request's failure), and
    // at green is told to carry on after its merge rather than to rerun a merged pull request's checks.
    [Fact]
    public void AnOpenWaiterWhoseMergeLandsIsAskedToCheckAndToldToCarryOnAtGreen()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var merge = Merged(Pr2, Now.AddMinutes(-5), "merge00002") with { Main = StillRed };

        var red = Poll(OwnedRed(ids[0], new StoodDown(ids[1], Pr2)), board, merge);
        Assert.Contains("Your merge landed after main went red", Assert.Single(red.Nudges, n => n.TaskId == ids[1]).Text);
        Assert.Equal([new StoodDown(ids[1], Pr2) { Merged = true }], red.State.RedMains[Repository].Told);
        Assert.Empty(Poll(red.State, board, merge).Nudges);

        var green = Poll(red.State, board, merge with { Main = GreenMain });
        Assert.Contains("Deskbar PR #2 is merged, so the green main carries it", Assert.Single(green.Nudges, n => n.TaskId == ids[1]).Text);
    }

    // Review finding: an heir whose own merge waited on the red main is not told that merge was its fix.
    [Fact]
    public void AnHeirsWaitingMergeIsNotItsFix()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var merge = Merged(Pr2, Now.AddMinutes(-30), "merge00002") with { Main = StillRed, CreatedAt = Now.AddHours(-1) };
        var told = Poll(OwnedRed(ids[0]), board, merge);
        Assert.Contains("its release waits", Assert.Single(told.Nudges, n => n.TaskId == ids[1]).Text);
        var ownerGone = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;

        var heir = Poll(told.State, ownerGone, merge);

        var text = Assert.Single(heir.Nudges, n => n.TaskId == ids[1]).Text;
        Assert.Contains("so you do now", text);
        Assert.Empty(Poll(heir.State, ownerGone, merge).Nudges);
    }

    // --- A MATRIX JOB RENAMES ITSELF (Deskbar-reports #160 and #161) ----------------------------------------------------

    // personalized-health on 2026-12-19: main went red on "tests / Tests (L6.2)" (run 50536979067 on f8f43ae), and the
    // run that turned it green (50539525178 on 9920c6a) passed the same job as "tests / Tests (L3.1, L5.1, L6.2)".
    static RepoWatchState RedOnL62(Guid owner) => RepoWatchState.Empty with
    {
        RedMains = new Dictionary<string, RedMain>
        {
            [Repository] = new RedMain("main", "f8f43ae", ["tests / Tests (L6.2)"], "https://x/l62", Now.AddMinutes(-30))
                { Head = "f8f43ae", Owner = owner },
        },
    };

    // A pass of the same job with the red one's matrix values among its own is the green: the red main ends, and the text
    // names the check by the name it passed under.
    [Fact]
    public void AMatrixJobThatRanTheRedValuesUnderANewNameTurnsMainGreen()
    {
        var (board, ids) = Board(Pr1);
        var green = MainAt("9920c6a", ("Changes", CheckState.Passed), ("tests / Tests (L3.1, L5.1, L6.2)", CheckState.Passed));

        var step = Poll(RedOnL62(ids[0]), board, Open(Pr1, HeadChecks.Pending, green));

        Assert.Empty(step.State.RedMains);
        var text = Assert.Single(step.Nudges, n => n.TaskId == ids[0]).Text;
        Assert.Contains("Main is green again: tests / Tests (L3.1, L5.1, L6.2) passed on main at 9920c6a.", text);
    }

    // A pass of the same job that did not run the red values (only L3.1 here) did not test what failed: main stays red.
    [Fact]
    public void AMatrixJobWithoutTheRedValuesLeavesMainRed()
    {
        var (board, ids) = Board(Pr1);
        var narrower = MainAt("9920c6a", ("tests / Tests (L3.1)", CheckState.Passed));

        var step = Poll(RedOnL62(ids[0]), board, Open(Pr1, HeadChecks.Pending, narrower));

        Assert.True(step.State.RedMains.ContainsKey(Repository));
        Assert.DoesNotContain(step.Nudges, n => n.Text.Contains("Main is green again"));
    }

    // A head that passed the wider job does not borrow the older red run of the narrower one from the commit below it
    // (MainOf), so main reads green there and not red.
    const string WiderPassAboveANarrowerRed = """
        {"data":{"repository":{
        "p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"9920c6a"}}},
        "defaultBranchRef":{"name":"main","target":{"oid":"9920c6a",
        "statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L3.1, L5.1, L6.2)","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/wide","steps":{"nodes":[{"conclusion":"SUCCESS"}]}}]}},
        "history":{"nodes":[
        {"oid":"9920c6a","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L3.1, L5.1, L6.2)","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/wide","steps":{"nodes":[{"conclusion":"SUCCESS"}]}}]}}},
        {"oid":"f8f43ae","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/l62","steps":{"nodes":[{"conclusion":"FAILURE"}]}},
        {"__typename":"CheckRun","name":"tests / Tests (L9.9)","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/l99","steps":{"nodes":[{"conclusion":"FAILURE"}]}}]}}}]}}}}}}
        """;

    [Fact]
    public void AWiderPassOnTheHeadHidesANarrowerRedBelowIt()
    {
        var main = RepoWatch.ParseRepository([Pr1], WiderPassAboveANarrowerRed).Value[0].Main.Value;

        // L6.2 ran on the head and passed; L9.9 did not run there, so its red below is still main's.
        Assert.Equal(
            [
                new MainCheck("tests / Tests (L3.1, L5.1, L6.2)", "https://x/wide", CheckState.Passed),
                new MainCheck("tests / Tests (L9.9)", "https://x/l99", CheckState.Failed) { Commit = "f8f43ae" },
            ],
            main.Checks);
    }

    // The three commits of report #204, personalized-health on 2026-12-24: 985e424 is the fix, 603b4fd broke main and
    // 4bfd756 is the commit before it, whose run passed the same job under a wider name (run 51663019902).
    static string FixAboveTheRedCommit(string fixRun, string redRun) => """
        {"data":{"repository":{
        "p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"985e424"}}},
        "defaultBranchRef":{"name":"main","target":{"oid":"985e424",
        "statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)",FIX_RUN,"detailsUrl":"https://x/fix"}]}},
        "history":{"nodes":[
        {"oid":"985e424","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)",FIX_RUN,"detailsUrl":"https://x/fix"}]}}},
        {"oid":"603b4fd","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L6.2)",RED_RUN,"detailsUrl":"https://x/l62"}]}}},
        {"oid":"4bfd756","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"tests / Tests (L3.1, L5.1, L6.2)",PASSED_RUN,"detailsUrl":"https://x/wide"}]}}}]}}}}}}
        """.Replace("FIX_RUN", fixRun).Replace("RED_RUN", redRun).Replace("PASSED_RUN", PassedRun);

    const string PassedRun = "\"status\":\"COMPLETED\",\"conclusion\":\"SUCCESS\"";
    const string RunningRun = "\"status\":\"IN_PROGRESS\",\"conclusion\":null";
    const string AbortedRun = "\"status\":\"COMPLETED\",\"conclusion\":\"CANCELLED\",\"steps\":{\"nodes\":[{\"conclusion\":\"FAILURE\"}]}";

    // Main is red at 603b4fd. Only a pass on that commit (its run repeated) or on one above it ends the red main: while the
    // fix's run goes on, the older pass on 4bfd756 is the only one there is, and it never ran the commit that broke main.
    [Theory]
    [InlineData(RunningRun, AbortedRun, null)]
    [InlineData(RunningRun, RunningRun, null)]
    [InlineData(PassedRun, AbortedRun, "985e424")]
    public void OnlyAPassOnTheRedCommitOrAboveItTurnsMainGreen(string fixRun, string redRun, string? greenAt)
    {
        var (board, ids) = Board(Pr1);
        var red = new RedMain("main", "603b4fd", ["tests / Tests (L6.2)"], "https://x/l62", Now.AddMinutes(-20)) { Head = "603b4fd", Owner = ids[0] };
        var state = RepoWatchState.Empty with { RedMains = new Dictionary<string, RedMain> { [Repository] = red } };

        var step = Poll(state, board, [.. RepoWatch.ParseRepository([Pr1], FixAboveTheRedCommit(fixRun, redRun)).Value]);

        Assert.Equal(greenAt is null, step.State.RedMains.ContainsKey(Repository));
        Assert.Equal(greenAt is null ? 0 : 1, step.Nudges.Count(n => n.Text.Contains($"Main is green again: tests / Tests (L6.2) passed on main at {greenAt}.")));
        Assert.Equal(greenAt is null ? 0 : 1, step.Nudges.Count(n => n.Text.Contains("Main is green again")));
    }

    // The red commit's own run, repeated and passed (a flaky test), is a green on the red commit. The docs-only head ran nothing.
    [Fact]
    public void ARepeatedRunOfTheRedCommitTurnsMainGreen()
    {
        var (board, ids) = Board(Pr1);
        MainCheck pass = new("build", "https://x/build", CheckState.Passed);
        var main = new MainFacts("main", "docs0001", [pass with { Commit = "bad0000001" }])
            { Recent = [new RecentCommit("docs0001", []), new RecentCommit("bad0000001", [pass])] };
        var red = new RedMain("main", "bad0000001", ["build"], "https://x/build", Now.AddMinutes(-20)) { Head = "bad0000001", Owner = ids[0] };
        var state = RepoWatchState.Empty with { RedMains = new Dictionary<string, RedMain> { [Repository] = red } };

        var step = Poll(state, board, Open(Pr1, HeadChecks.Pending, main));

        Assert.Empty(step.State.RedMains);
        Assert.Contains(step.Nudges, n => n.Text.Contains("Main is green again: build passed on main at bad0000."));
    }

    // Main went red on two checks and the fix's run has passed one of them. The other one is still running there and hides
    // its own failure on the commit below, so nothing looks failed: the green waits until it finishes. A skipped, cancelled
    // or renamed one (null: main has no such check any more) never finishes under its name, so it does not hold main red.
    [Theory]
    [InlineData(CheckState.Running, false)]
    [InlineData(CheckState.Failed, false)]
    [InlineData(CheckState.Passed, true)]
    [InlineData(CheckState.Other, true)]
    [InlineData(null, true)]
    public void ARedCheckStillRunningHoldsTheGreenBack(CheckState? windows, bool green)
    {
        var (board, ids) = Board(Pr1);
        var fix = windows is { } state
            ? MainAt("fix0000001", ("core", CheckState.Passed), ("windows", state))
            : MainAt("fix0000001", ("core", CheckState.Passed), ("windows-2025", CheckState.Running));

        var step = Poll(RedOnCoreAndWindows(ids[0], "windows"), board, Open(Pr1, HeadChecks.Pending, fix));

        Assert.Equal(green, !step.State.RedMains.ContainsKey(Repository));
        Assert.Equal(green ? 1 : 0, step.Nudges.Count(n => n.Text.Contains("Main is green again")));
    }

    // The same wait when the fix's run sits below a docs-only head, and when a matrix job runs a red value under another
    // name. A run on the commit before the break says nothing about the red one, so it holds nothing back.
    [Theory]
    [InlineData("fix0000001", "windows (net10)", false)]
    [InlineData("fix0000001", "windows (net9, net10)", false)]
    [InlineData("fix0000001", "windows (net9)", true)]
    [InlineData("old0000001", "windows (net9, net10)", true)]
    public void OnlyARunOfTheRedCheckOnTheRedCommitOrAboveHoldsTheGreenBack(string ranOn, string name, bool green)
    {
        var (board, ids) = Board(Pr1);
        var main = new MainFacts("main", "docs000001",
        [
            new MainCheck("core", "https://x/core", CheckState.Passed) { Commit = "fix0000001" },
            new MainCheck(name, "https://x/windows", CheckState.Running) { Commit = ranOn },
        ])
        {
            Recent = [new RecentCommit("docs000001", []), new RecentCommit("fix0000001", []), new RecentCommit("bad0000001", []), new RecentCommit("old0000001", [])],
        };

        var step = Poll(RedOnCoreAndWindows(ids[0], "windows (net10)"), board, Open(Pr1, HeadChecks.Pending, main));

        Assert.Equal(green, !step.State.RedMains.ContainsKey(Repository));
    }

    // "windows" failed at the first red commit, then "core" at a newer one that did not run "windows": the red main's Head is
    // the newer one. "windows", repeated on its own commit, still has to finish before main is green.
    [Fact]
    public void ARedCheckRepeatedOnTheFirstRedCommitHoldsTheGreenBack()
    {
        var (board, ids) = Board(Pr1);
        var state = RedOnCoreAndWindows(ids[0], "windows");
        var moved = state with { RedMains = new Dictionary<string, RedMain> { [Repository] = state.RedMains[Repository] with { Head = "bad0000002" } } };
        MainFacts Main(CheckState windows) => new("main", "fix0000001",
        [
            new MainCheck("core", "https://x/core", CheckState.Passed),
            new MainCheck("windows", "https://x/windows", windows) { Commit = "bad0000001" },
        ])
        {
            Recent = [new RecentCommit("fix0000001", []), new RecentCommit("bad0000002", []), new RecentCommit("bad0000001", [])],
        };

        Assert.True(Poll(moved, board, Open(Pr1, HeadChecks.Pending, Main(CheckState.Running))).State.RedMains.ContainsKey(Repository));
        Assert.Empty(Poll(moved, board, Open(Pr1, HeadChecks.Pending, Main(CheckState.Passed))).State.RedMains);
    }

    // As GitHub answers it, with the failed "windows" on the commit below. A running or queued one holds the green back; a
    // job that waits for a person's approval can wait for weeks, so it does not.
    [Theory]
    [InlineData("IN_PROGRESS", false)]
    [InlineData("QUEUED", false)]
    [InlineData("WAITING", true)]
    public void AJobWaitingForApprovalDoesNotHoldTheGreenBack(string status, bool green)
    {
        var (board, ids) = Board(Pr1);
        var json = """
            {"data":{"repository":{
            "p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"fix0000001"}}},
            "defaultBranchRef":{"name":"main","target":{"oid":"fix0000001",
            "statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"core","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/core"},
            {"__typename":"CheckRun","name":"windows","status":"STATUS","conclusion":null,"detailsUrl":"https://x/windows"}]}},
            "history":{"nodes":[
            {"oid":"fix0000001"},
            {"oid":"bad0000001","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"windows","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/red"}]}}}]}}}}}}
            """.Replace("\"STATUS\"", $"\"{status}\"");

        var step = Poll(RedOnCoreAndWindows(ids[0], "windows"), board, [.. RepoWatch.ParseRepository([Pr1], json).Value]);

        Assert.Equal(green, !step.State.RedMains.ContainsKey(Repository));
    }

    static RepoWatchState RedOnCoreAndWindows(Guid owner, string windows) => RepoWatchState.Empty with
    {
        RedMains = new Dictionary<string, RedMain>
        {
            [Repository] = new RedMain("main", "bad0000001", ["core", windows], "https://x/core", Now.AddMinutes(-20))
                { Head = "bad0000001", Owner = owner },
        },
    };

    // An include: leg beside the failed one, in the same run below a docs-only head, does not hide that failure (review
    // finding): only a check from a nearer commit, or the head's own, covers one below it.
    const string IncludeLegBesideAFailedLeg = """
        {"data":{"repository":{
        "p1":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"docs0001"}}},
        "defaultBranchRef":{"name":"main","target":{"oid":"docs0001",
        "statusCheckRollup":{"contexts":{"nodes":[]}},
        "history":{"nodes":[
        {"oid":"docs0001","statusCheckRollup":{"contexts":{"nodes":[]}}},
        {"oid":"code0001","statusCheckRollup":{"contexts":{"nodes":[
        {"__typename":"CheckRun","name":"test (ubuntu, true)","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/extra","steps":{"nodes":[{"conclusion":"SUCCESS"}]}},
        {"__typename":"CheckRun","name":"test (ubuntu)","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/plain","steps":{"nodes":[{"conclusion":"FAILURE"}]}}]}}}]}}}}}}
        """;

    [Fact]
    public void ALegOfTheSameRunDoesNotCoverAFailedLegBelowTheHead()
    {
        var main = RepoWatch.ParseRepository([Pr1], IncludeLegBesideAFailedLeg).Value[0].Main.Value;

        Assert.Contains(new MainCheck("test (ubuntu)", "https://x/plain", CheckState.Failed) { Commit = "code0001" }, main.Checks);
    }

    // A RED MAIN NOBODY CAN OWN GETS A FIX TASK (Deskbar task adf1e10d, RepoWatch.RedMainFixTask.cs). Main went red with no
    // merge to blame and nothing failing yet: after the short grace a fix task is wanted, filed beside the task with a pull
    // request there and started in its repo. Made, it is awaited (no failing pull request takes the fix from under it) and
    // no second one is wanted; once its session has joined, the next poll makes it the owner and tells it so.
    [Fact]
    public void ARedMainNobodyCanOwnGetsAFixTaskThatOwnsItOnceItsSessionJoins()
    {
        var (board, ids) = Board(Pr1);
        var seen = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State;
        var state = seen with { LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now } };
        Assert.True(state.RedMains[Repository].Owner.HasNoValue);

        // Within the grace a merge's follow or a pending pull request may still take it.
        Assert.Empty(RepoWatch.FixTasksWanted(state, board, Now));
        var later = Now + RepoWatch.FixTaskAfter;
        var wanted = Assert.Single(RepoWatch.FixTasksWanted(state, board, later));
        Assert.Equal(Repository, wanted.Repository);
        Assert.Equal(ids[0], wanted.Anchor.Id);
        Assert.Equal(@"C:\x", wanted.Folder);
        Assert.Equal("Fix red main in AppifySheets/Deskbar", wanted.Title);
        Assert.Contains("build failed on main at bad0000", wanted.Description);
        Assert.Contains("in a pull request of its own off main", wanted.Description);

        // Made: Claude's, related to the anchor, awaited, and wanted no more.
        var fixId = Guid.NewGuid();
        var made = board.AddRedMainFix(wanted.Title, wanted.Anchor.Id, later, fixId).Value;
        Assert.Equal(Assignee.Claude, made.Task.Assignee);
        Assert.Contains(ids[0], made.Task.Related);
        var awaiting = RepoWatch.WithFixTask(state, Repository, fixId);
        Assert.Equal(fixId, awaiting.RedMains[Repository].Awaits.Value);
        Assert.Empty(RepoWatch.FixTasksWanted(awaiting, made.Board, later));

        // Its session has not joined yet: Pr1 failing now does not take the fix, and the fix task stays awaited.
        var failing = RepoWatch.Poll(awaiting, made.Board, Repository, [Open(Pr1, HeadChecks.Failure, RedMain)], later);
        Assert.True(failing.State.RedMains[Repository].Owner.HasNoValue);
        Assert.Equal(fixId, failing.State.RedMains[Repository].Awaits.Value);
        Assert.DoesNotContain(failing.Nudges, n => n.TaskId == ids[0] && n.Text.Contains("so you do"));

        // Joined: it owns the fix and is told so.
        var joined = made.Board.Join(fixId, new TaskSession("sfix", @"C:\x", later, Maybe<DateTimeOffset>.None), later).Value;
        var owned = RepoWatch.Poll(failing.State, joined, Repository, [Open(Pr1, HeadChecks.Failure, RedMain)], later.AddMinutes(1));
        Assert.Equal(fixId, owned.State.RedMains[Repository].Owner.Value);
        Assert.Contains("Deskbar started your task to fix it", Assert.Single(owned.Nudges, n => n.TaskId == fixId).Text);
    }

    // A fix task closed before main is green is not replaced: FixTask stays set, so nothing more is wanted for that red main.
    [Fact]
    public void AClosedFixTaskIsNotReplaced()
    {
        var (board, _) = Board(Pr1);
        var seen = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State;
        var fixId = Guid.NewGuid();
        var made = board.AddRedMainFix("Fix red main", board.Tasks[0].Id, Now, fixId).Value;
        var closed = made.Board.Close(fixId, Now).Value;
        var state = RepoWatch.WithFixTask(seen, Repository, fixId) with { LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now } };

        var after = RepoWatch.Poll(state, closed, Repository, [Open(Pr1, HeadChecks.Pending, RedMain)], Now.AddMinutes(5));

        Assert.True(after.State.RedMains[Repository].Awaits.HasNoValue);
        Assert.Empty(RepoWatch.FixTasksWanted(after.State with { LastSuccess = state.LastSuccess.ToDictionary(kv => kv.Key, _ => Now.AddMinutes(5)) }, closed, Now.AddMinutes(5)));
    }

    // A fix task whose fix another task took (a merge's follow, `task red-main take`) is told once that it owns it now.
    [Fact]
    public void AFixTaskWhoseFixWentElsewhereIsToldOnce()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var seen = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State;
        var fixId = Guid.NewGuid();
        var made = board.AddRedMainFix("Fix red main", ids[0], Now, fixId).Value;
        var joined = made.Board.Join(fixId, new TaskSession("sfix", @"C:\x", Now, Maybe<DateTimeOffset>.None), Now).Value;
        var state = RepoWatch.WithFixTask(seen, Repository, fixId);
        var takenElsewhere = state with { RedMains = new Dictionary<string, RedMain> { [Repository] = state.RedMains[Repository] with { Owner = ids[1], Awaits = Maybe<Guid>.None } } };

        var first = RepoWatch.Poll(takenElsewhere, joined, Repository, [Open(Pr1, HeadChecks.Pending, RedMain)], Now.AddMinutes(1));
        var second = RepoWatch.Poll(first.State, joined, Repository, [Open(Pr1, HeadChecks.Pending, RedMain)], Now.AddMinutes(2));

        Assert.Contains("owns its fix now, so leave the fix to it", Assert.Single(first.Nudges, n => n.TaskId == fixId).Text);
        Assert.True(first.State.RedMains[Repository].FixTaskReleased);
        Assert.DoesNotContain(second.Nudges, n => n.TaskId == fixId);
    }

    // A fix task whose session never joins is awaited only for a while: then a failing pull request takes the fix again.
    [Fact]
    public void AFixTaskThatNeverStartsIsAwaitedOnlyForAWhile()
    {
        var (board, ids) = Board(Pr1);
        var seen = Poll(RepoWatchState.Empty, board, Open(Pr1, HeadChecks.Pending, RedMain)).State;
        var fixId = Guid.NewGuid();
        var made = board.AddRedMainFix("Fix red main", ids[0], Now, fixId).Value;
        var state = RepoWatch.WithFixTask(seen, Repository, fixId);

        var soon = RepoWatch.Poll(state, made.Board, Repository, [Open(Pr1, HeadChecks.Failure, RedMain)], Now.AddMinutes(5));
        Assert.Equal(fixId, soon.State.RedMains[Repository].Awaits.Value);

        var late = RepoWatch.Poll(state, made.Board, Repository, [Open(Pr1, HeadChecks.Failure, RedMain)], Now.AddMinutes(20));
        Assert.Equal(ids[0], late.State.RedMains[Repository].Owner.Value);
        Assert.Equal(fixId, late.State.RedMains[Repository].FixTask.Value);
    }
}
