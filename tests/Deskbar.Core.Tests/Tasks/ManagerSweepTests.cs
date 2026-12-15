using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// THE TIMED SWEEP (Deskbar task 636e2394, ManagerSweep): today's idle manager, not in a conversation with the user, is
// cleared into a fresh conversation every three hours, and its first turn looks over the whole board. The message also
// carries the shared pull requests Deskbar finds without a model (folded in from task 7a3194cb).
public sealed class ManagerSweepTests
{
    static readonly DateOnly today = new(2026, 12, 15);
    static readonly DateTimeOffset t0 = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    const string Manager = "aaaaaaaa-1111-2222-3333-444444444444";
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    static readonly Guid id2 = Guid.Parse("22222222-0000-0000-0000-000000000002");
    static readonly Guid id3 = Guid.Parse("33333333-0000-0000-0000-000000000003");

    static DateTimeOffset At(double hours) => t0.AddHours(hours);

    static ManagerRecord Record(DateTimeOffset? began = null) => new(Manager, today, t0, Began: began ?? t0);

    static ClaudeAgent Agent(bool busy) => new(Manager, Manager[..8], @"C:\state\manager", true, busy, ManagerSession.Name);

    static bool Due(ManagerRecord record, DateTimeOffset now, IReadOnlyCollection<ClaudeAgent>? listed = null,
        bool windowOpen = false, TimeSpan? idle = null, bool held = false) =>
        ManagerSweep.Due(record, listed ?? [Agent(busy: false)], today, now, windowOpen, idle ?? TimeSpan.FromMinutes(5), held);

    [Fact]
    public void DueOnceTheConversationIsThreeHoursOld()
    {
        Assert.False(Due(Record(), At(2.9)));
        Assert.True(Due(Record(), At(3)));
    }

    // Since moves with every wake, so a record that has Began counts from Began, not from the last wake.
    [Fact]
    public void CountsFromBeganNotTheLastWake()
    {
        var record = Record() with { Since = At(2.5) };
        Assert.True(Due(record, At(3)));
    }

    // A record saved before the sweep has no Began: it counts from Since.
    [Fact]
    public void OldRecordCountsFromSince()
    {
        var record = new ManagerRecord(Manager, today, At(1));
        Assert.False(Due(record, At(3.5)));
        Assert.True(Due(record, At(4)));
    }

    [Fact]
    public void OnlyTodaysManager() =>
        Assert.False(Due(Record() with { Day = today.AddDays(-1) }, At(5)));

    [Fact]
    public void NotWhileTheManagerIsBusy() =>
        Assert.False(Due(Record(), At(5), listed: [Agent(busy: true)]));

    // Waiting on a permission question or dialog is a turn in progress: a stop would kill it.
    [Fact]
    public void NotWhileTheManagerWaitsOnAPrompt() =>
        Assert.False(Due(Record(), At(5), listed: [Agent(busy: false) with { Waiting = true }]));

    // A manager that is down is the keeper's to bring back; one not listed at all is gone, and a sweep never starts a job.
    [Fact]
    public void NotWhileTheManagerIsDownOrGone()
    {
        Assert.False(Due(Record(), At(5), listed: [Agent(busy: false) with { HasProcess = false }]));
        Assert.False(Due(Record(), At(5), listed: []));
    }

    // A /clear typed in its terminal gives the job's row a conversation the record does not know: found by the job.
    [Fact]
    public void ABusyJobUnderAnotherConversationCounts() =>
        Assert.False(Due(Record(), At(5), listed: [new ClaudeAgent("bbbbbbbb-0000", Manager[..8], @"C:\state\manager", true, true, ManagerSession.Name)]));

    [Fact]
    public void NotWhileTheManagersQuestionIsOpen() =>
        Assert.False(Due(Record() with { Question = "Which first?" }, At(5)));

    [Fact]
    public void NotWhileItsAnswerIsUnread() =>
        Assert.False(Due(Record() with { Answer = "Two tasks collide." }, At(5)));

    [Fact]
    public void NotWhileItAnswersTheUser() =>
        Assert.False(Due(Record() with { Replying = true }, At(5)));

    [Fact]
    public void NotWhileItsDotIsLit() =>
        Assert.False(Due(Record() with { Unread = true }, At(5)));

    [Fact]
    public void NotWithinAnHourOfTheUsersMessage()
    {
        var record = Record() with { Messages = [new ManagerMessage(Guid.NewGuid(), At(4.5), "what's stuck?")] };
        Assert.False(Due(record, At(5)));
        Assert.True(Due(record, At(5.5)));
    }

    [Fact]
    public void NotWhileItsWindowIsOpen() =>
        Assert.False(Due(Record(), At(5), windowOpen: true));

    [Fact]
    public void NotWhileTheUserIsAway()
    {
        Assert.False(Due(Record(), At(5), idle: TimeSpan.FromHours(3)));
        Assert.True(Due(Record(), At(5), idle: TimeSpan.FromHours(2.9)));
    }

    [Fact]
    public void NotWhileTheUsagePaceHoldsDeskbarsWork() =>
        Assert.False(Due(Record(), At(5), held: true));

    // --- the shared pull requests (task 7a3194cb) -------------------------------------------------------------------

    static TaskItem Task(Guid id, string title, string statusLine = "", TaskStatus status = TaskStatus.InProgress) =>
        new(id, title, Maybe<Guid>.None, status, statusLine, Maybe<string>.None, t0, t0, t0, [], []);

    static readonly PullRequestLink Stock606 = new("Gepha", "stock-deploy", 606);

    static TaskItem Owner() => Task(id2, "Do a stock-deploy") with { PullRequests = [Stock606] };

    [Fact]
    public void ATaskNamingAnothersPullRequestByLabelIsFound()
    {
        var waiting = Task(id1, "WEB-726 Departures register", "Waits on stock-deploy #606 to merge");
        var pair = Assert.Single(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner()])));
        Assert.Equal((id1, id2, Stock606.Key), (pair.Waiting.Id, pair.Owner.Id, pair.Link.Key));
    }

    [Fact]
    public void ATaskLinkingAnothersPullRequestInACommentIsFound()
    {
        var waiting = Task(id1, "WEB-726") with
        {
            Comments = [new TaskComment(Guid.NewGuid(), Maybe<string>.None, t0, "blocked by https://github.com/gepha/Stock-Deploy/pull/606/files")],
        };
        Assert.Single(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner()])));
    }

    [Fact]
    public void AnotherNumberIsNotAMatch()
    {
        var waiting = Task(id1, "WEB-726", "Waits on stock-deploy #6061 and stock-deploy #60");
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner()])));
    }

    [Fact]
    public void ABareNumberIsNotAMatch()
    {
        var waiting = Task(id1, "WEB-726", "Waits on #606");
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner()])));
    }

    [Fact]
    public void LinkedTasksAreLeftAlone()
    {
        var waiting = Task(id1, "WEB-726", "Waits on stock-deploy #606");
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting with { Related = [id2] }, Owner()])));
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner() with { Related = [id1] }])));
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting with { ParentId = id2 }, Owner()])));
    }

    [Fact]
    public void ATaskSharingThePullRequestItselfIsNotWaitingOnIt()
    {
        var both = Task(id1, "WEB-726", "Waits on stock-deploy #606") with { PullRequests = [Stock606] };
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([both, Owner()])));
    }

    [Fact]
    public void ADoneTasksPullRequestHasLanded()
    {
        var waiting = Task(id1, "WEB-726", "Waits on stock-deploy #606");
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner() with { Status = TaskStatus.Done }])));
    }

    [Fact]
    public void TwoTasksNamingEachOthersPullRequestsAreOnePair()
    {
        var other = new PullRequestLink("Gepha", "web", 726);
        var a = Task(id1, "WEB-726", "Waits on stock-deploy #606") with { PullRequests = [other] };
        var b = Owner() with { StatusLine = "Pairs with web #726" };
        Assert.Single(ManagerSweep.SharedPullRequests(new TaskBoard([a, b])));
    }

    [Fact]
    public void AnotherOwnersRepositoryIsNotAMatch() =>
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([Task(id1, "WEB-726", "Waits on otherorg/stock-deploy #606"), Owner()])));

    [Fact]
    public void ClosedTasksAreLeftAlone()
    {
        var waiting = Task(id1, "WEB-726", "Waits on stock-deploy #606", TaskStatus.Closed);
        Assert.Empty(ManagerSweep.SharedPullRequests(new TaskBoard([waiting, Owner()])));
    }

    // --- the message -----------------------------------------------------------------------------------------------

    [Fact]
    public void TheMessageIsAWakeAndListsThePairs()
    {
        var waiting = Task(id1, "WEB-726 Departures register", "Waits on stock-deploy #606");
        var message = ManagerSweep.Message(new TaskBoard([waiting, Owner(), Task(id3, "Unrelated")]));

        Assert.StartsWith(ManagerWakes.Prefix, message);
        Assert.StartsWith(ManagerSweep.Opening, message);
        Assert.Contains("- 11111111 \"WEB-726 Departures register\" names stock-deploy #606, the pull request of 22222222 \"Do a stock-deploy\"", message);
        Assert.Contains("Never close a task or mark one a duplicate.", message);
    }

    [Fact]
    public void AQuietBoardListsNoPairs() =>
        Assert.DoesNotContain("Deskbar found tasks naming", ManagerSweep.Message(new TaskBoard([Owner()])));
}
