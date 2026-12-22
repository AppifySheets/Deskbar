using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A Done task's change shows a hollow ring until the running Deskbar holds it (task 8470d176; RunningChanges holds the
// rules, RunningChangeWatch the look, TaskService.DeliveryOf the answer the bar and the panel draw). GitHub is a fake
// here: a dictionary the test fills, so no test runs gh.
public sealed class RunningChangesTests
{
    static readonly DateTimeOffset Made = new(2026, 11, 25, 7, 0, 0, TimeSpan.Zero);

    const string Commit = "0123456789abcdef0123456789abcdef01234567";
    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.23", Commit);

    static readonly PullRequestLink Pr573 = new("AppifySheets", "Deskbar", 573);
    static readonly PullRequestLink Pr574 = new("AppifySheets", "Deskbar", 574);
    static readonly PullRequestLink Elsewhere = new("AppifySheets", "iam.ge", 537);

    static readonly TaskSession Session = new("s1", @"C:\repos\TaskSpaces", Made.AddHours(-1), Maybe<DateTimeOffset>.None);

    static readonly PullRequestArrival Running = new(PullRequestState.Merged, true);
    static readonly PullRequestArrival MergedNotHere = new(PullRequestState.Merged, false);
    static readonly PullRequestArrival Open = new(PullRequestState.Open, false);
    static readonly PullRequestArrival Closed = new(PullRequestState.Closed, false);

    // Another repository's merged pull request, as its look answers it: the state alone, never Running.
    static readonly PullRequestArrival MergedElsewhere = new(PullRequestState.Merged, false);

    // A board with one task, given the status and recorded pull requests.
    static (TaskBoard Board, Guid Id) Board(TaskStatus status, params PullRequestLink[] links)
    {
        var made = TaskBoard.Empty.Create("Subtask tick in thread", Maybe<Guid>.None, Session, Made, Guid.NewGuid()).Value;
        var board = links.Aggregate(made.Board, (b, l) => b.AddPullRequest(made.Task.Id, l, Made).Value);
        return (board.SetStatus(made.Task.Id, status, Made).Value, made.Task.Id);
    }

    static TaskItem Task(TaskStatus status, params PullRequestLink[] links)
    {
        var (board, id) = Board(status, links);
        return board.Tasks.Single(t => t.Id == id);
    }

    // A Done task with these pull requests, all reported deployed with the note.
    static TaskItem Reported(string note, params PullRequestLink[] links)
    {
        var (board, id) = Board(TaskStatus.Done, links);
        return board.MarkDeployed(id, note, Made.AddHours(1)).Value.Tasks.Single(t => t.Id == id);
    }

    const string Portal = "2026.11.25.39-3749d21 in the portal logs";

    static Dictionary<string, PullRequestArrival> Facts(params (PullRequestLink Link, PullRequestArrival Arrival)[] facts) =>
        facts.ToDictionary(f => f.Link.Key, f => f.Arrival);

    // --- the rule ------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_merged_change_not_in_this_build_is_shipping()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Pr573), Build, Facts((Pr573, MergedNotHere)));

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
        Assert.True(delivery.Shipping);
        Assert.Equal("Merged in Deskbar PR #573, not in this Deskbar (2.6.23) yet; it ships with the next release.", delivery.Note);
    }

    [Fact]
    public void A_change_this_build_holds_is_running()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Pr573), Build, Facts((Pr573, Running)));

        Assert.Equal(DeliveryStage.Running, delivery.Stage);
        Assert.False(delivery.Shipping);
        Assert.Equal("Running in this Deskbar (2.6.23).", delivery.Note);
    }

    [Fact]
    public void Every_pull_request_must_run_before_the_ring_fills()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Pr573, Pr574), Build, Facts((Pr573, Running), (Pr574, MergedNotHere)));

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
        Assert.DoesNotContain("#573", delivery.Note);
        Assert.Contains("#574", delivery.Note);
    }

    [Fact]
    public void An_open_pull_request_says_open_rather_than_merged()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Pr573, Pr574), Build, Facts((Pr573, MergedNotHere), (Pr574, Open)));

        Assert.Equal(DeliveryStage.Open, delivery.Stage);
        Assert.True(delivery.Shipping);
        Assert.Contains("Deskbar PR #574 is not merged yet.", delivery.Note);
    }

    [Fact]
    public void A_pull_request_closed_without_a_merge_is_left_out()
    {
        Assert.Equal(DeliveryStage.Running,
            RunningChanges.Of(Task(TaskStatus.Done, Pr573, Pr574), Build, Facts((Pr573, Running), (Pr574, Closed))).Stage);
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.Done, Pr574), Build, Facts((Pr574, Closed))));
    }

    [Fact]
    public void Not_asked_yet_is_checking_never_the_full_tick()
    {
        // Task 8db4c78e: one answer still to come draws the ring, not the disc that says the change runs, even when the
        // answers already in say it runs.
        Assert.Equal(new TaskDelivery(DeliveryStage.Checking, RunningChanges.CheckingNote),
            RunningChanges.Of(Task(TaskStatus.Done, Pr573, Pr574), Build, Facts((Pr573, Running))));
        Assert.True(RunningChanges.Of(Task(TaskStatus.Done, Pr573), Build, Facts()).Shipping);
    }

    [Fact]
    public void A_failed_look_keeps_the_full_tick()
    {
        // A pull request whose look failed is a claim Deskbar cannot make, either way: the full disc, as before.
        var unreachable = new HashSet<string> { Pr574.Key };
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.Done, Pr573, Pr574), Build, Facts((Pr573, MergedNotHere)), unreachable));
    }

    [Fact]
    public void Only_tasks_with_a_recorded_pull_request_count()
    {
        var facts = Facts((Pr573, MergedNotHere), (Elsewhere, MergedElsewhere));

        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.Done), Build, facts));
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.WaitingOnYou), Build, facts));
    }

    // --- an open task that is not Done (task 1afbd44f) --------------------------------------------------------------------

    [Theory]
    [InlineData(TaskStatus.WaitingOnYou)]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.Backlog)]
    public void A_task_not_done_yet_shows_the_merged_ring_and_the_deployed_disc(TaskStatus status)
    {
        // Petre: "we have two circles - one for merged and the other for deployed". A task waiting on a redeploy is not
        // Done, and its change is merged all the same.
        Assert.Equal(DeliveryStage.Merged, RunningChanges.Of(Task(status, Elsewhere), Build, Facts((Elsewhere, MergedElsewhere))).Stage);
        Assert.Equal(DeliveryStage.Merged, RunningChanges.Of(Task(status, Pr573), Build, Facts((Pr573, MergedNotHere))).Stage);
        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(Task(status, Pr573), Build, Facts((Pr573, Running))).Stage);
    }

    [Fact]
    public void A_task_not_done_yet_shows_nothing_before_its_merge()
    {
        // Open and Checking say nothing about a merge, and a failed look cannot tell: no mark on a task still being worked on.
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.WaitingOnYou, Pr573), Build, Facts((Pr573, Open))));
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.WaitingOnYou, Pr573, Pr574), Build, Facts((Pr573, MergedNotHere), (Pr574, Open))));
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.InProgress, Pr573), Build, Facts()));
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.InProgress, Pr573), Build, Facts(), new HashSet<string> { Pr573.Key }));
    }

    [Theory]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.Closed)]
    public void A_task_back_from_done_shows_no_mark_from_its_old_pull_requests(TaskStatus was)
    {
        // Reopened, woken by a comment, or on its schedule's next run: the recorded pull request is the finished work's,
        // so no disc sits on the new work. Done again, it shows as any Done task does.
        var back = Task(TaskStatus.InProgress, Pr573) with { StatusLog = [new StatusChange(Made, TaskStatus.InProgress, was), new StatusChange(Made.AddHours(1), was, TaskStatus.InProgress)] };

        Assert.Equal(TaskDelivery.None, RunningChanges.Of(back, Build, Facts((Pr573, Running))));
        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(back with { Status = TaskStatus.Done }, Build, Facts((Pr573, Running))).Stage);
    }

    // --- back at work after the deploy (task b6c34eb5) ----------------------------------------------------------------

    // A task not Done whose pull requests were reported deployed at Made + 1h, as #662 was on task 78d5481a.
    static TaskItem DeployedNotDone(TaskStatus status, params PullRequestLink[] links)
    {
        var (board, id) = Board(status, links);
        return board.MarkDeployed(id, Portal, Made.AddHours(1)).Value.Tasks.Single(t => t.Id == id);
    }

    static TaskComment Line(Maybe<string> author, DateTimeOffset at, string markdown) => new(Guid.NewGuid(), author, at, markdown);

    // 78d5481a's trace of Petre's yes: Deskbar set the question aside while Claude worked on his reply, at 09:20.
    static readonly TaskComment SetAside = Line(TaskComment.DeskbarAuthor, Made.AddHours(1).AddMinutes(6), $"{RepliedTasks.NoteOpening}  > Decide whether CI splits");

    [Fact]
    public void The_deployed_disc_goes_once_Petre_replies_after_the_report()
    {
        var task = DeployedNotDone(TaskStatus.InProgress, Elsewhere);
        var facts = Facts((Elsewhere, MergedElsewhere));
        var typed = task with { Comments = [SetAside] };
        var written = task with { Comments = [Line(Maybe<string>.None, Made.AddHours(2), "also split the CI")] };
        var relayed = task with { Comments = [Line(TaskComment.ManagerAuthor, Made.AddHours(2), $"{ManagerSession.QuoteMarker} also split the CI")] };

        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task, Build, facts).Stage);
        Assert.All(new[] { typed, written, relayed }, t => Assert.Equal(TaskDelivery.None, RunningChanges.Of(t, Build, facts)));
        // Done again, the disc is back.
        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(typed with { Status = TaskStatus.Done }, Build, facts).Stage);
    }

    [Fact]
    public void Lines_that_are_not_Petres_keep_the_disc()
    {
        var task = DeployedNotDone(TaskStatus.InProgress, Elsewhere);
        var after = Made.AddHours(2);
        var notices = new[]
        {
            Line(TaskComment.DeskbarAuthor, after, "Resumed by Deskbar at 09:20."),
            Line(TaskComment.ManagerAuthor, after, "From the manager: a deploy was reported."),
            Line("s1", after, "Reported."),
            // A session's `task comment` by id: stored with no author, marked FromClaude (review finding).
            Line(Maybe<string>.None, after, "deployed 2.6.170, try the chip") with { FromClaude = true },
        };

        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task with { Comments = notices }, Build, Facts((Elsewhere, MergedElsewhere))).Stage);
    }

    [Fact]
    public void A_reply_before_the_report_or_a_status_change_after_it_keeps_the_disc()
    {
        // The briefing's deploy flow: Petre says "redeployed" (before the report), the session runs `task deployed`, then
        // `task answered`, which moves Waiting to In progress after the report. Neither is new work (review finding).
        var task = DeployedNotDone(TaskStatus.InProgress, Elsewhere) with
        {
            Comments = [Line(Maybe<string>.None, Made.AddMinutes(50), "redeployed")],
            StatusLog = [new StatusChange(Made.AddHours(1).AddSeconds(20), TaskStatus.WaitingOnYou, TaskStatus.InProgress)],
        };

        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task, Build, Facts((Elsewhere, MergedElsewhere))).Stage);
    }

    [Fact]
    public void The_next_changes_report_brings_the_disc_back()
    {
        // Petre replied at Made + 2h; the second change was reported deployed at Made + 3h, past his words.
        var (board, id) = Board(TaskStatus.InProgress, Elsewhere);
        var second = new PullRequestLink("AppifySheets", "iam.ge", 540);
        var reply = Line(Maybe<string>.None, Made.AddHours(2), "also do the second");
        var first = board.MarkDeployed(id, Portal, Made.AddHours(1)).Value;
        var facts = Facts((Elsewhere, MergedElsewhere), (second, MergedElsewhere));

        // After his reply, the disc is off (the first report is older than his words).
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(first.Tasks.Single(t => t.Id == id) with { Comments = [reply] }, Build, facts));

        var task = first.AddPullRequest(id, second, Made.AddHours(2)).Value
            .MarkDeployed(id, Portal, Made.AddHours(3)).Value.Tasks.Single(t => t.Id == id)
            with { Comments = [reply] };

        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task, Build, facts).Stage);
    }

    [Fact]
    public void A_set_aside_line_written_late_for_a_comment_before_the_report_keeps_the_disc()
    {
        // He answered by comment at Made + 50m; the report landed at Made + 1h (a recipe's match); the session was resumed
        // later and Deskbar wrote the set-aside line at Made + 2h. His words came before the report (second review's finding).
        var task = DeployedNotDone(TaskStatus.InProgress, Elsewhere) with
        {
            Comments =
            [
                Line("s1", Made.AddMinutes(40), "Is the redeploy done?") with { Asks = true },
                Line(Maybe<string>.None, Made.AddMinutes(50), "redeployed"),
                Line(TaskComment.DeskbarAuthor, Made.AddHours(2), $"{RepliedTasks.NoteOpening}  > Is the redeploy done?"),
            ],
        };

        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task, Build, Facts((Elsewhere, MergedElsewhere))).Stage);
    }

    [Fact]
    public void A_disc_with_an_unreported_pull_request_has_no_time_and_stays()
    {
        // Pr573 runs in this build but was never reported, so Deskbar cannot tell when it arrived: the disc stays as before.
        var (board, id) = Board(TaskStatus.InProgress, Elsewhere);
        var task = board.MarkDeployed(id, Portal, Made.AddHours(1)).Value.AddPullRequest(id, Pr573, Made.AddHours(1)).Value.Tasks.Single(t => t.Id == id)
            with { Comments = [Line(Maybe<string>.None, Made.AddHours(2), "and another thing")] };

        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task, Build, Facts((Elsewhere, MergedElsewhere), (Pr573, Running))).Stage);
    }

    [Fact]
    public void A_reply_hides_only_the_disc_and_Arrived_still_says_it_runs()
    {
        // The merged ring of a second change stays: the ring says it is not running yet, which is true.
        var (board, id) = Board(TaskStatus.InProgress, Elsewhere);
        var ringed = board.MarkDeployed(id, Portal, Made.AddHours(1)).Value.AddPullRequest(id, Pr573, Made.AddHours(2)).Value.Tasks.Single(t => t.Id == id)
            with { Comments = [SetAside] };
        Assert.Equal(DeliveryStage.Merged, RunningChanges.Of(ringed, Build, Facts((Elsewhere, MergedElsewhere), (Pr573, MergedNotHere))).Stage);

        // RunningQuestions settles an update question by whether the change runs, not by the line's mark (review finding).
        var replied = DeployedNotDone(TaskStatus.WaitingOnYou, Elsewhere) with { Comments = [SetAside] };
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(replied, Build, Facts((Elsewhere, MergedElsewhere))));
        Assert.Equal(DeliveryStage.Running, RunningChanges.Arrived(replied, Build, Facts((Elsewhere, MergedElsewhere))).Stage);
    }

    [Fact]
    public void A_closed_task_shows_nothing()
    {
        // SetStatus refuses Closed (TaskBoard.Close is the way), so the record is closed directly.
        var closed = Task(TaskStatus.Done, Pr573) with { Status = TaskStatus.Closed };
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(closed, Build, Facts((Pr573, Running))));
    }

    // --- another repository: a reported deploy (phase 2) ----------------------------------------------------------------

    [Fact]
    public void A_change_merged_elsewhere_waits_for_its_deploy_report()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Elsewhere), Build, Facts((Elsewhere, MergedElsewhere)));

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
        Assert.True(delivery.Shipping);
        Assert.Equal("Merged in iam.ge PR #537, not reported deployed yet.", delivery.Note);
    }

    [Fact]
    public void A_change_open_elsewhere_says_it_is_not_merged()
    {
        var delivery = RunningChanges.Of(Task(TaskStatus.Done, Elsewhere), Build, Facts((Elsewhere, Open)));

        Assert.Equal(DeliveryStage.Open, delivery.Stage);
        Assert.Equal("iam.ge PR #537 is not merged yet.", delivery.Note);
    }

    [Fact]
    public void A_reported_deploy_runs_with_its_evidence()
    {
        var delivery = RunningChanges.Of(Reported(Portal, Elsewhere), Build, Facts((Elsewhere, MergedElsewhere)));

        Assert.Equal(DeliveryStage.Running, delivery.Stage);
        Assert.False(delivery.Shipping);
        Assert.Equal($"Deployed: {Portal}", delivery.Note);
    }

    [Fact]
    public void A_reported_deploy_runs_without_any_word_from_GitHub()
    {
        // gh missing or signed out: the report was measured where the app runs, so it is enough.
        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(Reported(Portal, Elsewhere), Build, Facts()).Stage);
    }

    [Fact]
    public void Unknown_and_unreported_elsewhere_is_checking_until_its_look_fails()
    {
        Assert.Equal(DeliveryStage.Checking, RunningChanges.Of(Task(TaskStatus.Done, Elsewhere), Build, Facts()).Stage);
        Assert.Equal(TaskDelivery.None, RunningChanges.Of(Task(TaskStatus.Done, Elsewhere), Build, Facts(), new HashSet<string> { Elsewhere.Key }));
    }

    [Fact]
    public void A_task_in_both_repositories_needs_both()
    {
        var task = Reported(Portal, Pr573, Elsewhere);

        var waiting = RunningChanges.Of(task, Build, Facts((Pr573, MergedNotHere)));
        Assert.Equal(DeliveryStage.Merged, waiting.Stage);
        Assert.Equal("Merged in Deskbar PR #573, not in this Deskbar (2.6.23) yet; it ships with the next release.", waiting.Note);

        var running = RunningChanges.Of(task, Build, Facts((Pr573, Running)));
        Assert.Equal(DeliveryStage.Running, running.Stage);
        Assert.Equal($"Deployed: {Portal} Running in this Deskbar (2.6.23).", running.Note);
    }

    [Fact]
    public void A_report_never_overrides_the_running_build()
    {
        // A Deskbar pull request reported deployed still waits for this copy to hold it.
        var delivery = RunningChanges.Of(Reported(Portal, Pr573), Build, Facts((Pr573, MergedNotHere)));

        Assert.Equal(DeliveryStage.Merged, delivery.Stage);
    }

    [Fact]
    public void A_pull_request_recorded_after_the_report_holds_the_ring_and_the_latest_note_is_shown()
    {
        var second = new PullRequestLink("AppifySheets", "iam.ge", 540);
        var (board, id) = Board(TaskStatus.Done, Elsewhere);
        var first = board.MarkDeployed(id, Portal, Made.AddHours(1)).Value.AddPullRequest(id, second, Made.AddHours(2)).Value;
        var facts = Facts((Elsewhere, MergedElsewhere), (second, MergedElsewhere));

        var waiting = RunningChanges.Of(first.Tasks.Single(), Build, facts);
        Assert.Equal(DeliveryStage.Merged, waiting.Stage);
        Assert.Equal("Merged in iam.ge PR #540, not reported deployed yet.", waiting.Note);

        var both = first.MarkDeployed(id, "2026.11.26.4-aa11bb2 on the health page", Made.AddHours(3)).Value;
        Assert.Equal("Deployed: 2026.11.26.4-aa11bb2 on the health page", RunningChanges.Of(both.Tasks.Single(), Build, facts).Note);
    }

    // --- recording a deploy (TaskBoard.MarkDeployed) -------------------------------------------------------------------

    [Fact]
    public void A_deploy_needs_a_note()
    {
        var (board, id) = Board(TaskStatus.Done, Elsewhere);

        Assert.True(board.MarkDeployed(id, "  ", Made).IsFailure);
    }

    [Fact]
    public void A_deploy_needs_a_recorded_pull_request()
    {
        var (board, id) = Board(TaskStatus.Done);

        var refused = board.MarkDeployed(id, Portal, Made);

        Assert.True(refused.IsFailure);
        Assert.Equal(TaskBoard.NoPullRequestToDeploy, refused.Error);
    }

    [Fact]
    public void A_deploy_records_every_pull_request_once()
    {
        var (board, id) = Board(TaskStatus.Done, Pr573, Elsewhere);
        var at = Made.AddHours(4);

        var once = board.MarkDeployed(id, $"  {Portal}\n", at).Value;
        var task = once.Tasks.Single();

        Assert.Equal([new DeployedPullRequest(Pr573.Key, at, Portal), new DeployedPullRequest(Elsewhere.Key, at, Portal)], task.Deployed);
        Assert.Equal(at, task.UpdatedAt);
        Assert.Equal(TaskStatus.Done, task.Status);
        // Reported again: nothing to record, the same board, so nothing is saved.
        Assert.Same(once, once.MarkDeployed(id, "again", at.AddHours(1)).Value);
    }

    // Deskbar-reports #49: a report stamped an open pull request of another repository beside the merged one.
    [Fact]
    public void A_deploy_leaves_a_pull_request_the_caller_knows_is_not_merged_unreported()
    {
        var (board, id) = Board(TaskStatus.Done, Pr573, Elsewhere);
        var at = Made.AddHours(4);

        var task = board.MarkDeployed(id, Portal, at, (_, l) => l.Key == Elsewhere.Key).Value.Tasks.Single();

        Assert.Equal([new DeployedPullRequest(Pr573.Key, at, Portal)], task.Deployed);
    }

    // Nothing left to stamp but unmerged ones: refused with the reason, so the session does not think it was recorded.
    [Fact]
    public void A_deploy_of_nothing_but_unmerged_pull_requests_is_refused_and_names_them()
    {
        var (board, id) = Board(TaskStatus.Done, Elsewhere);

        var refused = board.MarkDeployed(id, Portal, Made.AddHours(4), (_, _) => true);

        Assert.True(refused.IsFailure);
        Assert.Equal(TaskBoard.NotMergedToDeploy([Elsewhere.Label]), refused.Error);
    }

    [Fact]
    public void The_repository_compares_without_case()
    {
        var shouted = new PullRequestLink("appifysheets", "DESKBAR", 573);

        Assert.True(Build.Builds(shouted));
        Assert.Equal(DeliveryStage.Merged, RunningChanges.Of(Task(TaskStatus.Done, shouted), Build, Facts((Pr573, MergedNotHere))).Stage);
    }

    // --- what is looked at ---------------------------------------------------------------------------------------------

    [Fact]
    public void Only_open_or_unknown_pull_requests_of_open_tasks_are_looked_at()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573, Pr574, Elsewhere);
        // A second task, in progress: an open task shows the merged ring too (task 1afbd44f), so its pull request is asked.
        var other = board.Create("Still going", Maybe<Guid>.None, Session, Made, Guid.NewGuid()).Value;
        var pr600 = new PullRequestLink("AppifySheets", "Deskbar", 600);
        var both = other.Board.AddPullRequest(other.Task.Id, pr600, Made).Value;
        // A third, closed: off every surface, so its pull request is not asked.
        var gone = both.Create("Finished", Maybe<Guid>.None, Session, Made, Guid.NewGuid()).Value;
        var all = gone.Board.AddPullRequest(gone.Task.Id, new PullRequestLink("AppifySheets", "Deskbar", 601), Made).Value
            // A session is live on it, so the close goes the way "Stop Claude and close" does.
            .Close(gone.Task.Id, Made, stoppingClaude: true).Value;

        // The board's task order is not this test's business, so the keys are compared sorted.
        Assert.Equal(new[] { Pr573.Key, Pr574.Key, Elsewhere.Key, pr600.Key }.Order(), RunningChanges.ToLook(all, Build, Facts()).Select(l => l.Key).Order());
        Assert.Equal(new[] { Pr574.Key, Elsewhere.Key, pr600.Key }.Order(), RunningChanges.ToLook(all, Build, Facts((Pr573, MergedNotHere), (Pr574, Open))).Select(l => l.Key).Order());
        Assert.Empty(RunningChanges.ToLook(all, Build, Facts((Pr573, Running), (Pr574, Closed), (Elsewhere, MergedElsewhere), (pr600, Running))));
    }

    [Fact]
    public void A_pull_request_elsewhere_reported_deployed_is_still_asked_until_it_settles()
    {
        var (board, id) = Board(TaskStatus.Done, Pr573, Elsewhere);
        var reported = board.MarkDeployed(id, Portal, Made).Value;

        // A report does not fill an open pull request (review of phase 2), so its state is still wanted until it settles.
        Assert.Equal([Pr573.Key, Elsewhere.Key], RunningChanges.ToLook(reported, Build, Facts()).Select(l => l.Key));
        Assert.Equal([Pr573.Key], RunningChanges.ToLook(reported, Build, Facts((Elsewhere, MergedElsewhere))).Select(l => l.Key));
    }

    [Fact]
    public void A_report_does_not_fill_a_pull_request_that_is_still_open()
    {
        // The session checked the backend (537) and reported; the frontend (540) is still open, stamped by the same report.
        var frontend = new PullRequestLink("AppifySheets", "iam.ge", 540);
        var task = Reported(Portal, Elsewhere, frontend);

        var delivery = RunningChanges.Of(task, Build, Facts((Elsewhere, MergedElsewhere), (frontend, Open)));

        Assert.Equal(DeliveryStage.Open, delivery.Stage);
        Assert.Contains("iam.ge PR #540 is not merged yet.", delivery.Note);
        Assert.Equal(DeliveryStage.Running, RunningChanges.Of(task, Build, Facts((Elsewhere, MergedElsewhere), (frontend, MergedElsewhere))).Stage);
    }

    // --- reading gh and the version ------------------------------------------------------------------------------------

    [Fact]
    public void Gh_pr_view_with_the_merge_commit_is_read()
    {
        // As measured on 2026-11-25 for #570.
        var merged = RunningChanges.ParseMerge("""{"closedAt":"2026-11-25T17:53:11Z","mergeCommit":{"oid":"64599cabe05eb19aa6d6b026311003faafbcc9b8"},"state":"MERGED"}""");
        var open = RunningChanges.ParseMerge("""{"closedAt":null,"mergeCommit":null,"state":"OPEN"}""");

        Assert.Equal((PullRequestState.Merged, Maybe.From("64599cabe05eb19aa6d6b026311003faafbcc9b8"),
            Maybe.From(new DateTimeOffset(2026, 11, 25, 17, 53, 11, TimeSpan.Zero))), merged.Value);
        Assert.Equal(PullRequestState.Open, open.Value.State);
        Assert.True(open.Value.MergeCommit.HasNoValue);
        // Only a merge has a merge time (DeployNotices.Margin, Deskbar task c5629563).
        Assert.True(open.Value.MergedAt.HasNoValue);
    }

    [Fact]
    public void A_merged_pull_request_without_its_merge_commit_is_a_failure()
    {
        Assert.True(RunningChanges.ParseMerge("""{"closedAt":"2026-11-25T17:53:11Z","mergeCommit":null,"state":"MERGED"}""").IsFailure);
        Assert.True(RunningChanges.ParseMerge("not json").IsFailure);
    }

    [Theory]
    [InlineData("ahead", true)]
    [InlineData("identical", true)]
    [InlineData("behind", false)]
    [InlineData("diverged", false)]
    public void The_compare_status_says_whether_the_build_holds_the_merge(string status, bool holds) =>
        Assert.Equal(holds, RunningChanges.Contains(status).Value);

    [Fact]
    public void An_unknown_compare_status_is_a_failure() =>
        Assert.True(RunningChanges.Contains("""{"message":"Not Found"}""").IsFailure);

    [Fact]
    public void The_running_build_comes_from_the_informational_version()
    {
        var build = RunningBuild.Of("AppifySheets", "Deskbar", "2.6.23+0123456789ABCDEF0123456789abcdef01234567").Value;

        Assert.Equal("2.6.23", build.Version);
        Assert.Equal(Commit, build.Commit);
        // What a real build carries: the commit cut to ten digits (measured on the installed 2.6.28).
        Assert.Equal("5051c48433", RunningBuild.Of("AppifySheets", "Deskbar", "2.6.28+5051c48433").Value.Commit);
        Assert.True(RunningBuild.Of("AppifySheets", "Deskbar", "2.6.23").HasNoValue);
        Assert.True(RunningBuild.Of("AppifySheets", "Deskbar", "2.6.23+012345").HasNoValue);
    }

    // --- the watch and TaskService --------------------------------------------------------------------------------------

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed class Watch : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public Dictionary<string, Result<PullRequestArrival>> GitHub { get; } = [];
        public List<string> Looked { get; } = [];
        // The running commit each look was given, by pull request: this build's commit, or none for another repository.
        public Dictionary<string, Maybe<string>> Commits { get; } = [];
        public TaskService Tasks { get; }
        public RunningChangeWatch Watcher { get; }
        public int Pulses { get; private set; }

        public Watch(TaskBoard board)
        {
            Clock.AdvanceTo(Made.AddMinutes(1).UtcTicks);
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Tasks.Changed.Subscribe(_ => Pulses++);
            Watcher = new RunningChangeWatch(Tasks, Build, (link, commit) =>
            {
                Commits[link.Key] = commit;
                Looked.Add(link.Key);
                return System.Threading.Tasks.Task.FromResult(GitHub.TryGetValue(link.Key, out var answer) ? answer : Result.Failure<PullRequestArrival>("unknown"));
            }, Clock, System.Reactive.Concurrency.Scheduler.Immediate, Traced.Add);
        }

        // Every trace line the watch wrote.
        public List<string> Traced { get; } = [];

        public TaskDelivery Delivery => Tasks.DeliveryOf(Tasks.Board.Tasks.Single());

        public void Dispose() => Watcher.Dispose();
    }

    [Fact]
    public void The_watch_rings_a_merged_change_and_asks_once()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573);
        using var watch = new Watch(board);
        watch.GitHub[Pr573.Key] = MergedNotHere;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(DeliveryStage.Merged, watch.Delivery.Stage);
        Assert.Equal(Maybe.From(Commit), watch.Commits[Pr573.Key]);

        // Settled for this run: the running build cannot change without a restart.
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * 5);
        Assert.Equal([Pr573.Key], watch.Looked);
    }

    // Task 8db4c78e, the case Petre caught: a task turns Done (its pull request just merged) between two looks. Until the
    // next look answers it shows the Checking ring, never the full disc; then the ring the answer says.
    [Fact]
    public void A_task_turning_done_between_looks_is_checking_until_the_next_look()
    {
        // The pull request is recorded between the looks too: an open task's is asked as well (task 1afbd44f), so one
        // recorded before the first look would already be answered when the task turns Done.
        var (board, id) = Board(TaskStatus.InProgress);
        using var watch = new Watch(board);
        watch.GitHub[Pr573.Key] = MergedNotHere;
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(watch.Looked);

        Assert.True(watch.Tasks.AddPullRequest(id, Pr573).IsSuccess);
        Assert.True(watch.Tasks.MarkDone(id).IsSuccess);
        Assert.Equal(DeliveryStage.Checking, watch.Delivery.Stage);
        Assert.True(watch.Delivery.Shipping);

        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);
        Assert.Equal(DeliveryStage.Merged, watch.Delivery.Stage);
    }

    // A machine that cannot ask GitHub (every look of the last round failed: no gh, signed out, offline) keeps a task that
    // turns Done on the full disc, as before task 8db4c78e, rather than a ring for the minute until its own look fails.
    [Fact]
    public void Where_GitHub_cannot_be_asked_a_task_turning_done_keeps_the_full_tick()
    {
        var (first, _) = Board(TaskStatus.Done, Pr573);
        var made = first.Create("Second change", Maybe<Guid>.None, Session, Made, Guid.NewGuid()).Value;
        var board = made.Board.AddPullRequest(made.Task.Id, Pr574, Made).Value;
        using var watch = new Watch(board);

        // The fake GitHub answers nothing: the only look fails.
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.True(watch.Tasks.MarkDone(made.Task.Id).IsSuccess);

        Assert.Equal(TaskDelivery.None, watch.Tasks.DeliveryOf(watch.Tasks.Board.Tasks.Single(t => t.Id == made.Task.Id)));
    }

    // At a start the views learn the build before the first answer, so a Done task waits in Checking, not on the full
    // disc; and each answer lands on its own, so one task does not wait for every other pull request to be asked.
    [Fact]
    public void Each_answer_lands_as_it_comes()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573, Pr574);
        using var watch = new Watch(board);
        var seen = new List<DeliveryStage>();
        watch.Tasks.Changed.Subscribe(_ => seen.Add(watch.Delivery.Stage));
        watch.GitHub[Pr573.Key] = Running;
        watch.GitHub[Pr574.Key] = Running;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        // Checking at once, still Checking with one answer in, Running with both.
        Assert.Equal([DeliveryStage.Checking, DeliveryStage.Checking, DeliveryStage.Running], seen);
    }

    [Fact]
    public void An_open_pull_request_is_asked_again_until_it_merges()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573);
        using var watch = new Watch(board);
        watch.GitHub[Pr573.Key] = Open;
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(DeliveryStage.Open, watch.Delivery.Stage);

        watch.GitHub[Pr573.Key] = Running;
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);

        Assert.Equal(DeliveryStage.Running, watch.Delivery.Stage);
        Assert.Equal(2, watch.Looked.Count);
    }

    [Fact]
    public void A_failed_look_keeps_the_full_tick_and_after_three_in_a_row_waits_the_backoff()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573);
        using var watch = new Watch(board);

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(TaskDelivery.None, watch.Delivery);

        // The first failures are asked again at the next poll (task 5edf0e00): one timeout is not "keeps failing".
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * (RunningChangeWatch.FailuresBeforeBackoff - 1));
        Assert.Equal(RunningChangeWatch.FailuresBeforeBackoff, watch.Looked.Count);

        // Then not every minute: a commit GitHub has never seen fails every look, for good.
        watch.GitHub[Pr573.Key] = MergedNotHere;
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * 3);
        Assert.Equal(RunningChangeWatch.FailuresBeforeBackoff, watch.Looked.Count);
        Assert.Equal(TaskDelivery.None, watch.Delivery);

        watch.Clock.AdvanceBy(RunningChangeWatch.FailureBackoff.Ticks);
        Assert.Equal(RunningChangeWatch.FailuresBeforeBackoff + 1, watch.Looked.Count);
        Assert.Equal(DeliveryStage.Merged, watch.Delivery.Stage);
    }

    [Fact]
    public void One_failed_look_of_an_open_pull_request_is_asked_again_at_the_next_poll()
    {
        // Task 5edf0e00: Deskbar #999's look timed out once, 38 s after its merge, and with the backoff starting at that
        // one failure, the task's chip read "Waits for merge" (InboxTabs.HasOpenPullRequest) for half an hour.
        var (board, _) = Board(TaskStatus.InProgress, Pr573);
        using var watch = new Watch(board);
        watch.GitHub[Pr573.Key] = Open;
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(Maybe.From(PullRequestState.Open), watch.Tasks.StateOf(Pr573));

        watch.GitHub[Pr573.Key] = Result.Failure<PullRequestArrival>("gh.exe timed out after 20 s and was ended.");
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);
        watch.GitHub[Pr573.Key] = MergedNotHere;
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);

        Assert.Equal(Maybe.From(PullRequestState.Merged), watch.Tasks.StateOf(Pr573));
        Assert.Equal(3, watch.Looked.Count);
    }

    [Fact]
    public void A_newly_failing_pull_request_is_traced_while_another_keeps_failing()
    {
        // Task 5edf0e00: one flag stood for the whole watch, so while one pull request kept failing, another starting to
        // fail left no trace line at all.
        var (board, _) = Board(TaskStatus.Done, Pr573, Pr574);
        using var watch = new Watch(board);
        watch.GitHub[Pr574.Key] = Open;
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(watch.Traced);
        Assert.Contains(Pr573.Key, watch.Traced[0]);

        watch.GitHub.Remove(Pr574.Key);
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);

        Assert.Equal(2, watch.Traced.Count);
        Assert.Contains(Pr574.Key, watch.Traced[1]);
        Assert.DoesNotContain(Pr573.Key, watch.Traced[1]);
    }

    [Fact]
    public void Another_repository_is_asked_without_a_commit_and_marked_by_hand()
    {
        var (board, id) = Board(TaskStatus.Done, Elsewhere);
        using var watch = new Watch(board);
        watch.GitHub[Elsewhere.Key] = MergedElsewhere;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.True(watch.Commits[Elsewhere.Key].HasNoValue);
        Assert.Equal(DeliveryStage.Merged, watch.Delivery.Stage);
        Assert.True(watch.Tasks.CanMarkDeployed(watch.Tasks.Board.Tasks.Single()));

        // "Mark deployed": the ring fills at once (the board's own pulse redraws), and the item goes.
        Assert.True(watch.Tasks.MarkDeployed(id, TaskService.MarkedByHand).IsSuccess);
        Assert.Equal(new TaskDelivery(DeliveryStage.Running, "Deployed: Marked deployed by hand"), watch.Delivery);
        Assert.False(watch.Tasks.CanMarkDeployed(watch.Tasks.Board.Tasks.Single()));
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * 3);
        Assert.Single(watch.Looked);
    }

    [Fact]
    public void A_reported_task_shows_its_note_even_when_GitHub_cannot_be_asked()
    {
        var (board, id) = Board(TaskStatus.Done, Elsewhere);
        using var watch = new Watch(board.MarkDeployed(id, Portal, Made).Value);

        // The fake GitHub has no answer for it: the look fails, and an unknown state trusts the report.
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal([Elsewhere.Key], watch.Looked);
        Assert.Equal(new TaskDelivery(DeliveryStage.Running, $"Deployed: {Portal}"), watch.Delivery);
    }

    [Fact]
    public void Mark_deployed_is_offered_only_for_a_change_merged_elsewhere()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573);
        using var watch = new Watch(board);
        watch.GitHub[Pr573.Key] = MergedNotHere;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        // Merged into Deskbar but not in this build: no report can fill that ring, so no item.
        Assert.Equal(DeliveryStage.Merged, watch.Delivery.Stage);
        Assert.False(watch.Tasks.CanMarkDeployed(watch.Tasks.Board.Tasks.Single()));
    }

    [Fact]
    public void With_no_open_task_to_check_the_watch_asks_GitHub_nothing()
    {
        // Only a closed task holds a pull request: off every surface, so nothing is asked (task 1afbd44f asks for open
        // tasks that are not Done too).
        var (open, id) = Board(TaskStatus.InProgress, Pr573);
        var board = open.Close(id, Made, stoppingClaude: true).Value;
        using var watch = new Watch(board);

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(5).Ticks);

        Assert.Empty(watch.Looked);
    }

    [Fact]
    public void The_views_are_pulsed_only_when_an_answer_changes()
    {
        var (board, _) = Board(TaskStatus.Done, Pr573);
        using var watch = new Watch(board);
        watch.GitHub[Pr573.Key] = Open;
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        var afterFirst = watch.Pulses;

        // The same open answer again: nothing to redraw.
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);
        Assert.Equal(afterFirst, watch.Pulses);

        watch.GitHub[Pr573.Key] = Running;
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks);
        Assert.Equal(afterFirst + 1, watch.Pulses);
    }
}
