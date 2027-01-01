using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// TASK 6a4104c0: a task waiting on the user for a deploy had its session sit idle for an hour after the user deployed,
// because the session set no check of its own. Deskbar now wakes the idle session on a backing-off schedule (DeployWaits).
public sealed class DeployWaitsTests
{
    static readonly DateTimeOffset asked = new(2026, 11, 27, 15, 44, 0, TimeSpan.Zero);
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    static readonly PullRequestLink portal = new("AppifySheets", "portal", 579);
    const string Redeploy = "Mark stacks PR #309 ready and merge it, then Pull and redeploy the portal stack in Portainer.";

    static TaskSession Live(string id) => new(id, @"E:\repos\portal", asked.AddDays(-1), Maybe<DateTimeOffset>.None);
    static TaskSession Ended(string id) => new(id, @"E:\repos\portal", asked.AddDays(-1), asked.AddMinutes(-5));

    // A task waiting on the user with the question given, its pull request recorded and its session live. A deploy
    // hand-over (`task ask - --deploy`) unless the test says otherwise.
    static TaskItem Waiting(string question = Redeploy, TaskSession? session = null, bool handOver = true) =>
        new TaskItem(id1, "Cycle tracker", Maybe<Guid>.None, TaskStatus.WaitingOnYou, "", Maybe<string>.From(question),
            asked.AddDays(-1), asked, asked, [session ?? Live("s1")], [])
        with { PullRequests = [portal], WaitingSince = asked, QuestionIsDeploy = handOver };

    static readonly IReadOnlyDictionary<string, PullRequestArrival> merged =
        new Dictionary<string, PullRequestArrival> { [portal.Key] = new(PullRequestState.Merged, false) };

    static bool NotSelf(PullRequestLink link) => false;

    static readonly IReadOnlySet<string> nobodyBusy = new HashSet<string>();

    static WakeEntry Check(DateTimeOffset at, WakeReason reason = WakeReason.DeployCheck) => new(at, "s1", id1, reason);

    static DeployWaitStep Step(TaskItem task, DateTimeOffset now, ImmutableDictionary<Guid, DateTimeOffset>? tried = null,
        IReadOnlySet<string>? busy = null, IReadOnlyDictionary<string, PullRequestArrival>? states = null,
        IReadOnlySet<string>? limitHeld = null, bool atCap = false, DateTimeOffset? checkedAt = null) =>
        DeployWaits.Step(new TaskBoard([task]), busy ?? nobodyBusy, states ?? merged, NotSelf, now,
            checkedAt is { } at ? DeployWaits.CheckedAt([Check(at)]) : DeployWaits.CheckedAt([]), tried ?? ImmutableDictionary<Guid, DateTimeOffset>.Empty, limitHeld, atCap);

    // 2026-11-29, 13:50: two checks went out with 8 to 15 sessions running against a cap of 5, waited unread in the
    // inboxes of sessions nothing resumed, and the next slots were skipped. At the cap the slot is held, not spent.
    [Fact]
    public void At_the_cap_no_check_goes_out_and_the_slot_is_taken_once_under_it()
    {
        var during = Step(Waiting(), asked.AddMinutes(16), atCap: true);
        Assert.Empty(during.Nudge);
        Assert.False(during.Tried.ContainsKey(id1));
        var after = Step(Waiting(), asked.AddMinutes(25), during.Tried);
        Assert.Equal([id1], after.Nudge);
        Assert.Equal(asked.AddMinutes(25), after.Tried[id1]);
    }

    // The same on a usage limit that has not reset: the check would only wait in the stopped session's inbox.
    [Fact]
    public void A_session_held_by_the_usage_limit_is_checked_after_the_reset()
    {
        var held = new HashSet<string> { "s1" };
        var during = Step(Waiting(), asked.AddMinutes(16), limitHeld: held);
        Assert.Empty(during.Nudge);
        Assert.Equal([id1], Step(Waiting(), asked.AddMinutes(40), during.Tried).Nudge);
        // A held session of ANOTHER task holds nothing here.
        Assert.Equal([id1], Step(Waiting(), asked.AddMinutes(16), limitHeld: new HashSet<string> { "other" }).Nudge);
    }

    [Fact]
    public void The_schedule_backs_off_from_15_minutes_to_once_a_day()
    {
        Assert.Null(DeployWaits.LatestSlot(asked, asked.AddMinutes(14)));
        Assert.Equal(asked.AddMinutes(15), DeployWaits.LatestSlot(asked, asked.AddMinutes(15)));
        Assert.Equal(asked.AddMinutes(15), DeployWaits.LatestSlot(asked, asked.AddMinutes(44)));
        Assert.Equal(asked.AddMinutes(45), DeployWaits.LatestSlot(asked, asked.AddMinutes(45)));
        Assert.Equal(asked.AddMinutes(45), DeployWaits.LatestSlot(asked, asked.AddMinutes(94)));
        Assert.Equal(asked.AddMinutes(95), DeployWaits.LatestSlot(asked, asked.AddMinutes(95)));
        Assert.Equal(asked.AddMinutes(95), DeployWaits.LatestSlot(asked, asked.AddMinutes(95 + 359)));
        var sameDay = asked.AddMinutes(95).AddHours(6);
        Assert.Equal(sameDay, DeployWaits.LatestSlot(asked, sameDay));
        Assert.Equal(sameDay, DeployWaits.LatestSlot(asked, sameDay.AddHours(23)));
        Assert.Equal(sameDay.AddDays(1), DeployWaits.LatestSlot(asked, sameDay.AddDays(1)));
        Assert.Equal(sameDay.AddDays(40), DeployWaits.LatestSlot(asked, sameDay.AddDays(40).AddHours(23)));
    }

    // Task f75b93a4: on 2026-12-31 one question standing for days was checked 12 times, each check a cold reload of the
    // whole conversation. Polled every minute, a standing question is checked four times on its first day, then once a day.
    [Fact]
    public void A_question_standing_for_days_is_checked_once_a_day()
    {
        var checks = Enumerable.Range(0, 3 * 24 * 60)
            .Aggregate((Tried: ImmutableDictionary<Guid, DateTimeOffset>.Empty, At: ImmutableList<int>.Empty), (so, minute) =>
            {
                // Each check reaches its session at once.
                var step = Step(Waiting(), asked.AddMinutes(minute), so.Tried, checkedAt: so.At.IsEmpty ? null : asked.AddMinutes(so.At[^1]));
                return (step.Tried, step.Nudge.Count > 0 ? so.At.Add(minute) : so.At);
            }).At;
        Assert.Equal([15, 45, 95, 95 + 360, 95 + 360 + 1440, 95 + 360 + 2880], checks);
    }

    // The iam.ge case: asked at 15:44, the user deployed, and the session is woken at 15:59 to look.
    [Fact]
    public void An_idle_session_waiting_on_a_deploy_is_woken_15_minutes_after_the_ask()
    {
        Assert.Empty(Step(Waiting(), asked.AddMinutes(14)).Nudge);
        var step = Step(Waiting(), asked.AddMinutes(15));
        Assert.Equal([id1], step.Nudge);
        Assert.Equal(asked.AddMinutes(15), step.Tried[id1]);
    }

    // Task a193f19f: the iam.ge hand-over stood from 11-29 to 12-04 with no check, because its only pull request was
    // recorded as a deploy one (`task pr <url> --deploy`) and the wait read PullRequests alone.
    [Fact]
    public void A_deploy_hand_over_whose_pull_request_is_recorded_as_a_deploy_one_is_checked()
    {
        var task = Waiting() with
        {
            PullRequests = [], DeployPullRequests = [portal], DeployPullRequestsEnded = [portal.Key], QuestionIsDeploy = true,
        };
        var none = new Dictionary<string, PullRequestArrival>();
        Assert.Equal([id1], Step(task, asked.AddMinutes(15), states: none).Nudge);
        // GitHub's answer from before `task pr --deploy` moved it over stays Open for the life of the process; the end the
        // repository watch saw wins over it. Only Closed (never merged) does not ship.
        var stale = new Dictionary<string, PullRequestArrival> { [portal.Key] = new(PullRequestState.Open, false) };
        Assert.Equal([id1], Step(task, asked.AddMinutes(15), states: stale).Nudge);
        var closed = new Dictionary<string, PullRequestArrival> { [portal.Key] = new(PullRequestState.Closed, false) };
        Assert.Empty(Step(task, asked.AddMinutes(15), states: closed).Nudge);
        // Not ended yet: the repository watch tells the session of the merge instead.
        Assert.Empty(Step(task with { DeployPullRequestsEnded = [] }, asked.AddMinutes(15), states: none).Nudge);
        // Reported deployed: nothing left to check.
        var reported = task with { Deployed = [new DeployedPullRequest(portal.Key, asked.AddMinutes(5), "running")] };
        Assert.Empty(Step(reported, asked.AddMinutes(15), states: none).Nudge);
    }

    [Fact]
    public void A_slot_is_nudged_once_and_the_next_comes_30_minutes_later()
    {
        var first = Step(Waiting(), asked.AddMinutes(15));
        Assert.Empty(Step(Waiting(), asked.AddMinutes(30), first.Tried).Nudge);
        Assert.Equal([id1], Step(Waiting(), asked.AddMinutes(45), first.Tried).Nudge);
    }

    // A busy session is at work already; its slot is taken once it is quiet, not lost.
    [Fact]
    public void A_busy_session_is_woken_once_it_is_quiet()
    {
        var busy = new HashSet<string> { "s1" };
        var during = Step(Waiting(), asked.AddMinutes(16), busy: busy);
        Assert.Empty(during.Nudge);
        Assert.Equal([id1], Step(Waiting(), asked.AddMinutes(20), during.Tried).Nudge);
    }

    // A release restarts Deskbar several times a day and forgets the tries; the wake ledger keeps every check that went out
    // from being made again. A slot that passed while Deskbar was off is still owed: with a day between checks, a computer
    // off every night at that hour would otherwise never check.
    [Fact]
    public void After_a_restart_a_check_made_is_not_repeated_and_a_missed_one_is_made_once()
    {
        var sameDay = asked.AddMinutes(95).AddHours(6);
        Assert.Empty(Step(Waiting(), sameDay.AddHours(3), checkedAt: sameDay.AddMinutes(1)).Nudge);

        var morning = sameDay.AddDays(1).AddHours(9);
        Assert.Equal([id1], Step(Waiting(), morning, checkedAt: sameDay.AddMinutes(1)).Nudge);
        Assert.Empty(Step(Waiting(), morning.AddHours(1), checkedAt: morning).Nudge);
    }

    // Review finding: a check skipped because the session had no waiter spent its slot, so the next came a day later.
    [Fact]
    public void A_check_that_did_not_reach_its_session_is_tried_again_after_two_hours()
    {
        var day = asked.AddMinutes(95).AddHours(6).AddDays(3);
        var first = Step(Waiting(), day, checkedAt: day.AddDays(-1));
        Assert.Equal([id1], first.Nudge);
        Assert.Empty(Step(Waiting(), day.AddMinutes(119), first.Tried, checkedAt: day.AddDays(-1)).Nudge);
        Assert.Equal([id1], Step(Waiting(), day.AddHours(2), first.Tried, checkedAt: day.AddDays(-1)).Nudge);
        // One that got there is not.
        Assert.Empty(Step(Waiting(), day.AddHours(2), first.Tried, checkedAt: day.AddMinutes(1)).Nudge);
    }

    // Only a deploy check counts: another wake of the same task did not look at the deploy.
    [Fact]
    public void The_last_check_is_the_latest_deploy_check_in_the_wake_ledger()
    {
        var at = DeployWaits.CheckedAt([Check(asked.AddHours(2)), Check(asked.AddHours(1)), Check(asked.AddHours(3), WakeReason.UserComment)]);
        Assert.Equal(asked.AddHours(2), Assert.Single(at).Value);
    }

    // A task waiting on the user for something else (clinical questions, with an earlier pull request merged) is not woken.
    [Fact]
    public void A_question_that_does_not_mention_a_deploy_is_not_checked()
    {
        Assert.Empty(Step(Waiting("Answer the three clinical questions in PR 578 and merge it.", handOver: false), asked.AddHours(1)).Nudge);
    }

    // Deskbar-reports #157 and #185: the word "deploy" in a plain question woke its session on the schedule, though the
    // user had a decision to make and no deploy was pending. Only a question asked with --deploy is checked.
    [Fact]
    public void A_plain_question_that_mentions_a_deploy_is_not_checked()
    {
        const string decision = "Who fixes the two code gaps? The deploy pull request is merged.";
        Assert.Empty(Step(Waiting(decision, handOver: false), asked.AddHours(1)).Nudge);
        Assert.Empty(Step(Waiting(Redeploy, handOver: false), asked.AddHours(1)).Nudge);
    }

    // Deskbar-reports #185: the session said it cannot see the deploy (`task deployed - --unknown`), so a check could only
    // hear the same again, whichever way the next question was asked.
    [Fact]
    public void A_task_whose_session_cannot_see_the_deploy_is_not_checked()
    {
        var unknown = new DeployUnknownReport(asked.AddMinutes(-5), "no access to Portainer");
        Assert.Empty(Step(Waiting() with { DeployUnknown = unknown }, asked.AddHours(1)).Nudge);
        // Cleared by a new pull request or a deploy report, the hand-over is checked again.
        Assert.Equal([id1], Step(Waiting(), asked.AddHours(1)).Nudge);
    }

    [Fact]
    public void A_task_with_no_merged_change_waiting_for_a_deploy_is_not_checked()
    {
        var open = new Dictionary<string, PullRequestArrival> { [portal.Key] = new(PullRequestState.Open, false) };
        Assert.Empty(Step(Waiting(), asked.AddHours(1), states: open).Nudge);
        Assert.Empty(Step(Waiting(), asked.AddHours(1), states: new Dictionary<string, PullRequestArrival>()).Nudge);
        var reported = Waiting() with { Deployed = [new DeployedPullRequest(portal.Key, asked.AddMinutes(5), "2026.11.27.53 in the log")] };
        Assert.Empty(Step(reported, asked.AddHours(1)).Nudge);
    }

    // Resuming a dead session once a day for good costs more than the check is worth.
    [Fact]
    public void A_task_whose_session_has_ended_is_not_checked()
    {
        Assert.Empty(Step(Waiting(session: Ended("s1")), asked.AddHours(1)).Nudge);
    }

    // Review finding: a stop-then-resume delivery, a VS Code reload or a snooze takes the session off the list for a poll.
    // Forgetting the slot then would nudge the same slot again once the session is back.
    [Fact]
    public void A_session_off_the_list_for_a_poll_is_not_nudged_twice_for_one_slot()
    {
        var first = Step(Waiting(), asked.AddMinutes(15));
        var gone = Step(Waiting(session: Ended("s1")), asked.AddMinutes(16), first.Tried);
        Assert.Empty(gone.Nudge);
        Assert.Empty(Step(Waiting(), asked.AddMinutes(17), gone.Tried).Nudge);
    }

    [Fact]
    public void A_closed_task_is_forgotten()
    {
        var first = Step(Waiting(), asked.AddMinutes(15));
        var closed = Waiting() with { Status = TaskStatus.Closed, Question = Maybe<string>.None };
        Assert.Empty(Step(closed, asked.AddMinutes(16), first.Tried).Tried);
    }

    // The check is Deskbar's, not the user replying: read as a reply it would set aside the question it checks.
    [Fact]
    public void The_check_is_known_as_Deskbars_and_is_more_than_a_Stop_nudge()
    {
        var text = SessionBriefing.DeployCheck(Waiting());
        Assert.True(SessionBriefing.DeliveredByDeskbar(text));
        Assert.False(SessionBriefing.FromTheUser(text));
        Assert.Contains("task answered", text);
        Assert.Contains("task deployed", text);
        Assert.Contains(Redeploy, text);
    }
}
