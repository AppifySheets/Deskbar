using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// MERGE IS ENOUGH (Deskbar#1409, Core/Tasks/MergeIsEnough.cs): a repository with the switch on ends a change at its merge.
// The delivery rule (RunningChanges) counts a merged pull request there as running, the texts a session reads name the
// switch, and the stored list is kept lower case and once per repository. GitHub is a dictionary the test fills.
public sealed class MergeIsEnoughTests
{
    static readonly DateTimeOffset Made = new(2026, 12, 16, 7, 0, 0, TimeSpan.Zero);
    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.300", "0123456789abcdef0123456789abcdef01234567");

    static readonly PullRequestLink Stock = new("gepha-geo", "stock", 790);
    static readonly PullRequestLink Portal = new("AppifySheets", "iam.ge", 537);
    static readonly PullRequestLink Own = new("AppifySheets", "Deskbar", 1410);

    static readonly PullRequestArrival Merged = new(PullRequestState.Merged, false);
    static readonly PullRequestArrival Open = new(PullRequestState.Open, false);

    static readonly TaskSession Session = new("s1", @"C:\repos\stock", Made.AddHours(-1), Maybe<DateTimeOffset>.None);

    static readonly IReadOnlyList<string> Switched = ["gepha-geo/stock"];

    static bool Covered(PullRequestLink link) => MergeIsEnough.Covers(Switched, link);

    static TaskItem Task(TaskStatus status, params PullRequestLink[] links)
    {
        var made = TaskBoard.Empty.Create("Keyboard search in the add window", Maybe<Guid>.None, Session, Made, Guid.NewGuid()).Value;
        var board = links.Aggregate(made.Board, (b, l) => b.AddPullRequest(made.Task.Id, l, Made).Value);
        return board.SetStatus(made.Task.Id, status, Made).Value.Tasks.Single(t => t.Id == made.Task.Id);
    }

    static Dictionary<string, PullRequestArrival> Facts(params (PullRequestLink Link, PullRequestArrival Arrival)[] facts) =>
        facts.ToDictionary(f => f.Link.Key, f => f.Arrival);

    // --- the delivery rule ----------------------------------------------------------------------------------------------

    [Fact]
    public void A_merged_pull_request_in_a_switched_repository_runs_with_no_deploy_report()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Stock), Build, Facts((Stock, Merged)), mergeIsEnough: Covered);

        Assert.Equal(DeliveryStage.Running, delivery.Stage);
        Assert.False(delivery.Shipping);
        Assert.Equal("Merged; merge is enough in gepha-geo/stock.", delivery.Note);
    }

    [Fact]
    public void Without_the_switch_the_same_task_keeps_the_hollow_ring()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Stock), Build, Facts((Stock, Merged)));

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
        Assert.True(delivery.Shipping);
    }

    [Fact]
    public void An_open_pull_request_in_a_switched_repository_is_still_open()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Stock), Build, Facts((Stock, Open)), mergeIsEnough: Covered);

        Assert.Equal(DeliveryStage.Open, delivery.Stage);
    }

    [Fact]
    public void A_pull_request_in_an_unswitched_repository_still_owes_its_deploy()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Stock, Portal), Build, Facts((Stock, Merged), (Portal, Merged)),
            mergeIsEnough: Covered);

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
        Assert.Equal("Merged in iam.ge PR #537, not reported deployed yet.", delivery.Note);
    }

    [Fact]
    public void Deskbars_own_repository_waits_for_the_running_build_even_when_switched()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Own), Build, Facts((Own, Merged)), mergeIsEnough: _ => true);

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
    }

    [Fact]
    public void An_open_task_whose_switched_change_merged_shows_the_disc()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.InProgress, Stock), Build, Facts((Stock, Merged)), mergeIsEnough: Covered);

        Assert.Equal(DeliveryStage.Running, delivery.Stage);
    }

    [Fact]
    public void A_reply_after_the_merge_takes_the_disc_off_an_open_task_and_one_before_it_does_not()
    {
        // The merge is the "seen running" of a switched pull request (review finding on the back-at-work rule).
        var facts = Facts((Stock, Merged with { MergedAt = Made.AddHours(1) }));
        TaskItem Replied(DateTimeOffset at) => Task(TaskStatus.InProgress, Stock) with
        {
            Comments = [new TaskComment(Guid.NewGuid(), Maybe<string>.None, at, "it does not filter by warehouse")],
        };

        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Replied(Made.AddHours(2)), Build, facts, mergeIsEnough: Covered));
        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(Replied(Made.AddMinutes(30)), Build, facts, mergeIsEnough: Covered).Stage);
    }

    [Fact]
    public void Deskbars_own_repository_cannot_be_switched_on()
    {
        Assert.True(MergeIsEnough.Key("AppifySheets/Deskbar").IsFailure);
    }

    // --- the stored list ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_key_is_lower_case_and_a_bad_one_is_refused()
    {
        Assert.Equal("gepha-geo/stock", MergeIsEnough.Key("  Gepha-Geo/Stock ").Value);
        Assert.True(MergeIsEnough.Key("stock").IsFailure);
    }

    [Fact]
    public void Switching_on_adds_once_and_off_takes_it_out_in_any_case()
    {
        IReadOnlyList<string> none = [];
        var on = MergeIsEnough.With(none, "gepha-geo/stock", true);

        Assert.Equal(["gepha-geo/stock"], on);
        Assert.Same(on, MergeIsEnough.With(on, "gepha-geo/stock", true));
        Assert.Empty(MergeIsEnough.With(on, "GEPHA-GEO/STOCK", false));
        Assert.Same(none, MergeIsEnough.With(none, "gepha-geo/stock", false));
    }

    // --- what a session reads -------------------------------------------------------------------------------------------

    [Fact]
    public void The_task_names_its_switched_repositories_from_pull_requests_and_folder()
    {
        Assert.Equal(["gepha-geo/stock"], MergeIsEnough.Of(Task(TaskStatus.InProgress, Stock, Portal), Switched));
        Assert.Equal(["gepha-geo/stock"], MergeIsEnough.Of(Task(TaskStatus.InProgress), Switched, Maybe.From("Gepha-Geo/Stock")));
        Assert.Empty(MergeIsEnough.Of(Task(TaskStatus.InProgress, Portal), Switched));
    }

    [Fact]
    public void No_switched_repository_adds_no_line()
    {
        Assert.Equal("", MergeIsEnough.Line([]));
        Assert.DoesNotContain("Merge is enough", SessionBriefing.Reevaluate(Task(TaskStatus.InProgress, Portal)));
    }

    [Fact]
    public void Reevaluate_and_the_stalled_ask_name_the_switch()
    {
        var task = Task(TaskStatus.InProgress, Stock);

        Assert.Contains("Merge is enough in gepha-geo/stock", SessionBriefing.Reevaluate(task, Switched));
        Assert.Contains("Merge is enough in gepha-geo/stock", SessionBriefing.StalledNudge(task, Switched));
    }

    // --- no deploy hand-over where the merge is enough (report #128, task c10f6305) ---------------------------------------

    [Fact]
    public void The_line_rules_out_the_deploy_hand_over_too()
    {
        Assert.Contains("no deskbar.cmd task ask --deploy", MergeIsEnough.Line(Switched));
    }

    [Fact]
    public void A_task_ends_at_its_merge_only_when_every_recorded_pull_request_is_switched()
    {
        Assert.True(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress, Stock), Switched));
        // A stock pull request beside an unswitched one still owes that one's deploy, a fair hand-over.
        Assert.False(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress, Stock, Portal), Switched));
        Assert.False(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress, Portal), Switched));
        // Recorded pull requests decide; the folder does not switch an unswitched one on.
        Assert.False(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress, Portal), Switched, Maybe.From("gepha-geo/stock")));
    }

    [Fact]
    public void A_task_with_nothing_recorded_ends_at_its_merge_by_its_folder_alone()
    {
        // The report's case: a review-only task on a colleague's stock pull request, which its task never recorded.
        Assert.True(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress), Switched, Maybe.From("Gepha-Geo/Stock")));
        Assert.False(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress), Switched, Maybe.From("AppifySheets/iam.ge")));
        Assert.False(MergeIsEnough.EndsAtMerge(Task(TaskStatus.InProgress), Switched));
    }

    [Fact]
    public void The_stalled_ask_and_reevaluate_say_a_deploy_that_runs_by_itself_is_never_asked()
    {
        var task = Task(TaskStatus.InProgress, Portal);

        Assert.Contains(SessionBriefing.SelfRunningDeploy, SessionBriefing.StalledNudge(task));
        Assert.Contains(SessionBriefing.SelfRunningDeploy, SessionBriefing.Reevaluate(task));
        Assert.Contains("never for one that runs by itself", SessionBriefing.ParkedNudge);
    }
}
