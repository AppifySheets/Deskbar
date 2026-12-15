using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// THE TASK INSPECTOR (Deskbar task 9a61011a, TaskInspection): what is wrong across the board, found without a model, for
// the manager to act on in the timed sweep or when the user presses Inspect. Each check has a grace period, and each
// leaves alone what waits on purpose (a question to the user, a task already Done, a red main someone owns).
public sealed class TaskInspectionTests
{
    static readonly DateTimeOffset t0 = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    static readonly Guid id2 = Guid.Parse("22222222-0000-0000-0000-000000000002");
    const string Session1 = "aaaaaaaa-0000-0000-0000-000000000001";
    static readonly PullRequestLink Pr = new("AppifySheets", "Deskbar", 1349);

    static DateTimeOffset At(double hours) => t0.AddHours(hours);

    // A Claude task (one live session) last changed at t0.
    static TaskItem Task(Guid id, string title, TaskStatus status = TaskStatus.InProgress) =>
        new(id, title, Maybe<Guid>.None, status, "", Maybe<string>.None, t0, t0, t0,
            [new TaskSession(Session1, @"E:\repos\x", t0, Maybe<DateTimeOffset>.None)], []);

    static ClaudeAgent Agent(bool busy) => new(Session1, Session1[..8], @"E:\repos\x", true, busy, "task");

    static InspectionFacts Facts(IReadOnlyList<TaskItem> tasks, DateTimeOffset now, IReadOnlyList<HeldWake>? held = null,
        IReadOnlyCollection<ClaudeAgent>? listed = null, RepoWatchState? watch = null,
        IReadOnlyDictionary<string, DateTimeOffset>? turns = null, Func<PullRequestLink, Maybe<PullRequestState>>? stateOf = null) =>
        new(new TaskBoard(tasks), watch ?? RepoWatchState.Empty, listed ?? [], held ?? [], 9, 8,
            turns ?? new Dictionary<string, DateTimeOffset>(), stateOf ?? (_ => Maybe<PullRequestState>.None), now);

    static IReadOnlyList<Finding> Find(InspectionFacts facts) => TaskInspection.Find(facts);

    // --- held wakes (the d9e8af73 case: release-run nudges under "Waiting for a slot" for an hour) ------------------

    [Fact]
    public void AMessageHeldHalfAnHourIsAFinding()
    {
        var finding = Assert.Single(Find(Facts([Task(id1, "Release")], At(1), held: [new HeldWake(id1, "watch nudge", TimeSpan.FromMinutes(31))])));
        Assert.Equal(FindingKind.HeldWake, finding.Kind);
        Assert.Equal(id1, finding.TaskId.Value);
        Assert.Contains("11111111 \"Release\"", finding.Line);
    }

    [Fact]
    public void AMessageHeldBrieflyIsNot() =>
        Assert.Empty(Find(Facts([Task(id1, "Release")], At(1), held: [new HeldWake(id1, "watch nudge", TimeSpan.FromMinutes(10))])));

    // Several held for one task make one line, with the longest wait.
    [Fact]
    public void OneLinePerTask()
    {
        var finding = Assert.Single(Find(Facts([Task(id1, "Release")], At(3), held:
            [new HeldWake(id1, "watch nudge", TimeSpan.FromMinutes(40)), new HeldWake(id1, "comment", TimeSpan.FromMinutes(150))])));
        Assert.Contains("comment", finding.Line);
        Assert.Contains("2 hours", finding.Line);
    }

    // A closed task's held message is dropped by the waker's next pass: not a finding.
    [Fact]
    public void AClosedTasksHeldMessageIsNot() =>
        Assert.Empty(Find(Facts([Task(id1, "Release", TaskStatus.Closed)], At(1), held: [new HeldWake(id1, "watch nudge", TimeSpan.FromHours(1))])));

    // --- stuck sessions --------------------------------------------------------------------------------------------

    [Fact]
    public void ASessionBusyForHoursWithNothingSaidIsStuck()
    {
        var finding = Assert.Single(Find(Facts([Task(id1, "Fix the bar")], At(4), listed: [Agent(busy: true)],
            turns: new Dictionary<string, DateTimeOffset> { [Session1] = At(0.5) })));
        Assert.Equal(FindingKind.Stuck, finding.Kind);
        Assert.Contains("aaaaaaaa", finding.Line);
        Assert.Contains("3 hours", finding.Line);
    }

    // A turn that began recently is a session that just picked up work, however old the task's last change.
    [Fact]
    public void ARecentTurnIsNotStuck() =>
        Assert.Empty(Find(Facts([Task(id1, "Fix the bar")], At(4), listed: [Agent(busy: true)],
            turns: new Dictionary<string, DateTimeOffset> { [Session1] = At(3.5) })));

    // An idle session is the stall rule's (StalledTasks), and one waiting on a permission prompt is the user's.
    [Fact]
    public void IdleOrPromptedSessionsAreNotStuck()
    {
        Assert.Empty(Find(Facts([Task(id1, "Fix the bar")], At(4), listed: [Agent(busy: false)])));
        Assert.Empty(Find(Facts([Task(id1, "Fix the bar")], At(4), listed: [Agent(busy: true) with { Waiting = true }])));
    }

    [Fact]
    public void ATaskSaidSomethingRecentlyIsNotStuck() =>
        Assert.Empty(Find(Facts([Task(id1, "Fix the bar") with { UpdatedAt = At(2) }], At(4), listed: [Agent(busy: true)])));

    [Fact]
    public void ATaskWaitingOnTheUserIsNotStuck() =>
        Assert.Empty(Find(Facts([Task(id1, "Fix the bar") with { Question = "Merge it?" }], At(4), listed: [Agent(busy: true)])));

    // --- merged work nobody finishes -------------------------------------------------------------------------------

    [Fact]
    public void MergedAndQuietForHoursIsAFinding()
    {
        var task = Task(id1, "Every slot is free") with { PullRequests = [Pr] };
        var watch = RepoWatchState.Empty with { Seen = new Dictionary<string, PullRequestState> { [Pr.Key] = PullRequestState.Merged } };
        var finding = Assert.Single(Find(Facts([task], At(3), watch: watch)));
        Assert.Equal(FindingKind.MergedUnfinished, finding.Kind);
        Assert.Contains(Pr.Label, finding.Line);
    }

    // The running-change watch's answer counts when the repo watch has not seen the pull request.
    [Fact]
    public void TheRunningChangeWatchsAnswerCounts()
    {
        var task = Task(id1, "Every slot is free") with { PullRequests = [Pr] };
        Assert.Single(Find(Facts([task], At(3), stateOf: _ => PullRequestState.Merged)));
    }

    [Fact]
    public void OpenOrUnknownOrRecentIsNot()
    {
        var task = Task(id1, "Every slot is free") with { PullRequests = [Pr] };
        Assert.Empty(Find(Facts([task], At(3), stateOf: _ => PullRequestState.Open)));
        Assert.Empty(Find(Facts([task], At(3))));
        Assert.Empty(Find(Facts([task], At(1), stateOf: _ => PullRequestState.Merged)));
    }

    // Done is finished work waiting for the user to close; a question puts the next move with the user.
    [Fact]
    public void DoneOrAskingIsNot()
    {
        var task = Task(id1, "Every slot is free") with { PullRequests = [Pr] };
        Assert.Empty(Find(Facts([task with { Status = TaskStatus.Done }], At(3), stateOf: _ => PullRequestState.Merged)));
        Assert.Empty(Find(Facts([task with { Question = "Merge #1349?" }], At(3), stateOf: _ => PullRequestState.Merged)));
    }

    // Every pull request closed unmerged is not merged work.
    [Fact]
    public void AllClosedUnmergedIsNot() =>
        Assert.Empty(Find(Facts([Task(id1, "x") with { PullRequests = [Pr] }], At(3), stateOf: _ => PullRequestState.Closed)));

    // --- red mains nobody takes ------------------------------------------------------------------------------------

    static RepoWatchState Red(Maybe<Guid> owner, double redAt = 0) =>
        RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain>
            {
                ["appifysheets/deskbar"] = new RedMain("main", "abc1234", ["build"], "https://github.com/AppifySheets/Deskbar/actions/runs/1", At(redAt)) { Owner = owner },
            },
        };

    [Fact]
    public void ARedMainWithNoOwnerIsAFinding()
    {
        var finding = Assert.Single(Find(Facts([], At(1), watch: Red(Maybe<Guid>.None))));
        Assert.Equal(FindingKind.RedMainUntaken, finding.Kind);
        Assert.True(finding.TaskId.HasNoValue);
        Assert.Contains("appifysheets/deskbar main", finding.Line);
        Assert.Contains("build", finding.Line);
    }

    [Fact]
    public void ARedMainOwnedByATaskInFlightIsNot() =>
        Assert.Empty(Find(Facts([Task(id2, "Fix main")], At(1), watch: Red(id2))));

    // A record can outlive its owner: an owner that is Done or closed no longer fixes it.
    [Fact]
    public void ARedMainWhoseOwnerIsDoneIsAFinding() =>
        Assert.Single(Find(Facts([Task(id2, "Fix main", TaskStatus.Done)], At(1), watch: Red(id2))));

    [Fact]
    public void AFreshRedMainIsNot() =>
        Assert.Empty(Find(Facts([], At(1), watch: Red(Maybe<Guid>.None, redAt: 0.9))));

    // --- GitHub issues and their tasks ---------------------------------------------------------------------------

    static readonly IssueLink Issue = new("AppifySheets", "Deskbar", 1400);

    static InboxThread Thread(IssueLink link, double quietHours, bool intake = false) =>
        new(link, "Bar flickers", "", "colleague", "MEMBER", At(2 - quietHours), intake);

    static InspectionFacts WithIssues(IReadOnlyList<TaskItem> tasks, IReadOnlyList<InboxThread> assigned, IReadOnlyList<InboxThread>? unassigned = null) =>
        Facts(tasks, At(2)) with { Issues = new IssueSnapshot(At(2), assigned, unassigned ?? []) };

    [Fact]
    public void AnAssignedIssueNoTaskHoldsIsAFinding()
    {
        var finding = Assert.Single(Find(WithIssues([], [Thread(Issue, 2)])));
        Assert.Equal(FindingKind.AssignedUnlinked, finding.Kind);
        Assert.Contains(Issue.Url, finding.Line);
    }

    // A fresh assignment is the Claude inbox's to take first.
    [Fact]
    public void AFreshAssignmentIsNot() =>
        Assert.Empty(Find(WithIssues([], [Thread(Issue, 0.5)])));

    // Held by the task's issues, its pull requests, or its link or label in the task's own words.
    [Fact]
    public void AnAssignedIssueATaskHoldsIsNot()
    {
        var byIssue = Task(id1, "Fix flicker") with { Issues = [new TaskIssue(Issue, IssueSide.Picked, null, false)] };
        var byWords = Task(id1, "Fix flicker") with { Description = $"See {Issue.Url}" };
        var byLabel = Task(id1, "Deskbar #1400 flicker");
        var byPull = Task(id1, "x") with { PullRequests = [new PullRequestLink("AppifySheets", "Deskbar", 1400)] };
        Assert.All(new[] { byIssue, byWords, byLabel, byPull }, task => Assert.Empty(Find(WithIssues([task], [Thread(Issue, 2)]))));
    }

    // "#14000" is not "#1400".
    [Fact]
    public void ALongerNumberIsNotTheIssue() =>
        Assert.Single(Find(WithIssues([Task(id1, "Deskbar #14000")], [Thread(Issue, 2)])));

    [Fact]
    public void AnAssignedIssueWhoseTaskIsClosedIsAFinding()
    {
        var closed = Task(id1, "Fix flicker", TaskStatus.Closed) with { Issues = [new TaskIssue(Issue, IssueSide.Picked, null, false)] };
        var finding = Assert.Single(Find(WithIssues([closed], [Thread(Issue, 2)])));
        Assert.Equal(FindingKind.AssignedClosedTask, finding.Kind);
        Assert.Equal(id1, finding.TaskId.Value);
    }

    [Fact]
    public void AnUnassignedClaudeIssueNoTaskHoldsIsAFinding()
    {
        var finding = Assert.Single(Find(WithIssues([], [], [Thread(Issue, 3, intake: true)])));
        Assert.Equal(FindingKind.UnassignedClaude, finding.Kind);
        Assert.Contains("colleague", finding.Line);
        Assert.Empty(Find(WithIssues([Task(id1, "Deskbar #1400")], [], [Thread(Issue, 3, intake: true)])));
    }

    // No snapshot (gh missing, never ran): no issue findings, never a guess.
    [Fact]
    public void NoSnapshotNoIssueFindings() =>
        Assert.Empty(Find(Facts([], At(2))));

    [Fact]
    public void ATaskWhosePickedIssueClosedAndWentQuietIsAFinding()
    {
        var task = Task(id1, "Fix flicker") with { Issues = [new TaskIssue(Issue, IssueSide.Picked, null, true)] };
        var finding = Assert.Single(Find(Facts([task], At(3))));
        Assert.Equal(FindingKind.IssueClosedTaskOpen, finding.Kind);
        Assert.Empty(Find(Facts([task], At(1))));
        Assert.Empty(Find(Facts([task with { Status = TaskStatus.Done }], At(3))));
        Assert.Empty(Find(Facts([task with { Issues = [new TaskIssue(Issue, IssueSide.Picked, null, false)] }], At(3))));
    }

    // The repositories the board works in, most used first, less Team intake's and the briefing issues'.
    [Fact]
    public void ScanReposSkipsIntakeAndBriefings()
    {
        var tasks = new[]
        {
            Task(id1, "a") with { PullRequests = [new PullRequestLink("AppifySheets", "Deskbar", 1), new PullRequestLink("Gepha", "stock", 2)] },
            Task(id2, "b") with
            {
                PullRequests = [new PullRequestLink("AppifySheets", "Deskbar", 3)],
                Issues = [new TaskIssue(new IssueLink("appifysheets", "deskbar-tasks", 206), IssueSide.Briefing, null, false)],
            },
        };
        Assert.Equal(["appifysheets/deskbar"], TaskInspection.ScanRepos(new TaskBoard(tasks), ["Gepha/stock"]));
        Assert.Equal(["appifysheets/deskbar", "gepha/stock"], TaskInspection.ScanRepos(new TaskBoard(tasks), []));
    }

    [Fact]
    public void TheSectionSaysWhatToDoWithIssues()
    {
        var section = TaskInspection.Section(Find(WithIssues([], [Thread(Issue, 2)], [Thread(new IssueLink("Gepha", "stock", 9), 2, true)])), 2, 8);
        Assert.Contains("task add -", section);
        Assert.Contains("Team intake", section);
    }

    // The assigned threads labelled claude are the Claude inbox's, also those it leaves alone on purpose.
    [Fact]
    public void TheInboxsOwnThreadsAreNot() =>
        Assert.Empty(Find(Facts([], At(2)) with
        {
            Issues = new IssueSnapshot(At(2), [Thread(Issue, 2)], []) { InboxOwns = [Thread(Issue, 2)] },
        }));

    // A snapshot from a scan long ago (gh signed out since) is no evidence of anything now.
    [Fact]
    public void AStaleSnapshotGivesNoIssueFindings() =>
        Assert.Empty(Find(Facts([], At(4)) with { Issues = new IssueSnapshot(At(2), [Thread(Issue, 2)], []) }));

    // A finding handed to the manager is not handed again within a day; a new one is.
    [Fact]
    public void ASweepHandsEachFindingOnceADay()
    {
        var finding = new Finding(FindingKind.HeldWake, id1, "x");
        var (first, reported) = TaskInspection.Unreported([finding], new Dictionary<string, DateTimeOffset>(), At(0));
        Assert.Single(first);
        var (again, kept) = TaskInspection.Unreported([finding, new Finding(FindingKind.Stuck, id1, "y")], reported, At(3));
        Assert.Equal(FindingKind.Stuck, Assert.Single(again).Kind);
        Assert.Single(TaskInspection.Unreported([finding], kept, At(25)).Fresh);
    }

    // Findings with no task are told apart by their repository or link.
    [Fact]
    public void AFindingWithNoTaskIsKeyedByItsSubject() =>
        Assert.NotEqual(new Finding(FindingKind.RedMainUntaken, Maybe<Guid>.None, "a/b main red").Key,
            new Finding(FindingKind.RedMainUntaken, Maybe<Guid>.None, "a/c main red").Key);

    // --- the messages ----------------------------------------------------------------------------------------------

    [Fact]
    public void TheSectionNamesTheSlotsAndWhatToDo()
    {
        var findings = Find(Facts([Task(id1, "Release")], At(1), held: [new HeldWake(id1, "watch nudge", TimeSpan.FromHours(1))]));
        var section = TaskInspection.Section(findings, 9, 8);
        Assert.Contains("9 of 8 sessions count as running", section);
        Assert.Contains("task start <id> --anyway", section);
        Assert.Contains("- 11111111 \"Release\"", section);
    }

    [Fact]
    public void NothingFoundIsAnEmptySection() =>
        Assert.Equal("", TaskInspection.Section([], 2, 8));

    // On demand the manager is woken even with nothing found, so the user hears the inspection ran.
    [Fact]
    public void TheOnDemandMessageIsAWakeEitherWay()
    {
        Assert.StartsWith(ManagerWakes.Prefix, TaskInspection.Message([], 2, 8));
        Assert.Contains("found nothing wrong", TaskInspection.Message([], 2, 8));
        var findings = Find(Facts([], At(1), watch: Red(Maybe<Guid>.None)));
        Assert.Contains("task add -", TaskInspection.Message(findings, 2, 8));
    }

    // The sweep carries the section after its own instructions, before the closing rules.
    [Fact]
    public void TheSweepCarriesTheSection()
    {
        var message = ManagerSweep.Message(new TaskBoard([]), "INSPECTOR SECTION\n");
        Assert.True(message.IndexOf("INSPECTOR SECTION", StringComparison.Ordinal) < message.IndexOf("Never close a task", StringComparison.Ordinal));
    }

    // At most PerKind lines of a kind.
    [Fact]
    public void ABadHourStaysReadable()
    {
        var tasks = Enumerable.Range(1, 12).Select(i => Task(Guid.NewGuid(), $"t{i}")).ToList();
        var held = tasks.Select(t => new HeldWake(t.Id, "nudge", TimeSpan.FromHours(1))).ToList();
        var section = TaskInspection.Section(Find(Facts(tasks, At(1), held: held)), 9, 8);
        Assert.Contains("and 2 more like these", section);
    }
}
