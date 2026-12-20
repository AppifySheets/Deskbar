using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Keeping a waiting session's prompt cache warm (task c7626c04, KeepWarm and KeepWarmDesk): which sessions, when their
// cache is warm, whether a round pays, the budget, and how the hooks tell a round from work.
public class KeepWarmTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    static TaskSession Session(string id, int minutesAgo = 600) => new(id, @"E:\repos\X", Now.AddMinutes(-minutesAgo), Maybe<DateTimeOffset>.None);

    static TaskItem Task(TaskStatus status, Maybe<string> question, params TaskSession[] sessions) =>
        new(Guid.NewGuid(), "t", Maybe<Guid>.None, status, "", question, Now.AddDays(-1), Now.AddHours(-2), Now.AddDays(-1),
            sessions, Array.Empty<TaskComment>());

    static TaskItem Asking(DateTimeOffset asked, string session = "s1") =>
        Task(TaskStatus.WaitingOnYou, "merge it?", Session(session)) with { WaitingSince = asked };

    static readonly IReadOnlyDictionary<string, DateTimeOffset> NoneHeld = new Dictionary<string, DateTimeOffset>();

    // A billed call `minutesAgo` before Now that sent `prompt` tokens, nearly all of them read from the cache.
    static UsageCall Call(int minutesAgo, long prompt, long written = 500) =>
        new("k", Now.AddMinutes(-minutesAgo), "claude-opus-5-5", 2, 0, written, prompt - written - 2, 100, false);

    static KeepWarmCandidate Candidate(DateTimeOffset? since = null, bool asked = true) =>
        new(Guid.NewGuid(), "t", Session("s1"), since ?? Now.AddHours(-1), asked);

    static Result<KeepWarmPlan> Judge(KeepWarmCandidate candidate, Maybe<UsageCall> last, Maybe<long> measured = default,
        double spent = 0, bool missed = false, TimeSpan? life = null) =>
        KeepWarm.Judge(candidate, last, life ?? ResumeCompaction.HourCache, measured, spent, missed, Now, TimeZoneInfo.Utc);

    // --- which sessions -------------------------------------------------------------------------------------------

    [Fact]
    public void A_task_asking_the_user_is_a_candidate_from_its_ask()
    {
        var asked = Now.AddDays(-3);
        var task = Asking(asked);

        var candidate = Assert.Single(KeepWarm.Candidates(new TaskBoard([task]), NoneHeld));

        Assert.Equal(task.Id, candidate.TaskId);
        Assert.Equal("s1", candidate.Session.Id);
        Assert.Equal(asked, candidate.Since);
        Assert.True(candidate.Asked);
    }

    // The user (2026-11-29): "i want to answer every question or close the task". Answered (back in progress, no question),
    // Done or closed takes the task out at once, however long it asked.
    [Theory]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.Closed)]
    public void An_answered_done_or_closed_task_is_out(TaskStatus status) =>
        Assert.Empty(KeepWarm.Candidates(new TaskBoard([Asking(Now.AddHours(-1)) with { Status = status, Question = Maybe<string>.None }]), NoneHeld));

    [Fact]
    public void A_done_task_is_out_even_with_work_held_for_it()
    {
        var task = Task(TaskStatus.Done, Maybe<string>.None, Session("s1"));

        Assert.Empty(KeepWarm.Candidates(new TaskBoard([task]), new Dictionary<string, DateTimeOffset> { ["s1"] = Now }));
    }

    [Fact]
    public void A_session_whose_work_the_cap_holds_is_a_candidate_from_its_hold()
    {
        var task = Task(TaskStatus.InProgress, Maybe<string>.None, Session("old", 900), Session("s1", 600));
        var heldAt = Now.AddMinutes(-20);

        var candidate = Assert.Single(KeepWarm.Candidates(new TaskBoard([task]), new Dictionary<string, DateTimeOffset> { ["s1"] = heldAt }));

        Assert.Equal("s1", candidate.Session.Id);
        Assert.Equal(heldAt, candidate.Since);
        Assert.False(candidate.Asked);
    }

    [Fact]
    public void Only_the_latest_session_counts_and_a_cleared_one_never()
    {
        var older = Task(TaskStatus.InProgress, Maybe<string>.None, Session("old", 900), Session("s1", 600));
        var cleared = Asking(Now.AddHours(-1)) with { Sessions = [Session("s1") with { ReplacedAt = Now.AddHours(-1) }] };

        Assert.Empty(KeepWarm.Candidates(new TaskBoard([older]), new Dictionary<string, DateTimeOffset> { ["old"] = Now }));
        Assert.Empty(KeepWarm.Candidates(new TaskBoard([cleared]), NoneHeld));
    }

    // Task 7b445bda: the session Claude Code lists running is the one kept warm, even when an ended copy joined later,
    // so keep-warm warms the session the reserve stop acted on.
    [Fact]
    public void The_listed_session_is_kept_warm_over_a_later_joined_copy()
    {
        var task = Task(TaskStatus.InProgress, Maybe<string>.None, Session("first", 900), Session("copy", 600));
        var held = new Dictionary<string, DateTimeOffset> { ["first"] = Now };
        var listed = new[] { new ClaudeAgent("first", Maybe.From("fi"), @"E:\repos\X", true, false, "") { HasProcess = false } };

        Assert.Equal("first", Assert.Single(KeepWarm.Candidates(new TaskBoard([task]), held, listed)).Session.Id);
        Assert.Empty(KeepWarm.Candidates(new TaskBoard([task]), held));
    }

    // Review of the branch: a session that moved is the latest of two open tasks; one candidate, the task it is on now.
    [Fact]
    public void A_session_on_two_tasks_is_one_candidate_of_the_task_it_is_on()
    {
        var left = Asking(Now.AddHours(-2)) with { Sessions = [Session("s1", 600) with { Ended = Now.AddMinutes(-300) }] };
        var now = Asking(Now.AddHours(-1)) with { Sessions = [Session("s1", 200)] };

        var candidate = Assert.Single(KeepWarm.Candidates(new TaskBoard([left, now]), NoneHeld));

        Assert.Equal(now.Id, candidate.TaskId);
    }

    // --- warm or cold ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_warm_session_is_kept_and_its_round_is_due_fifty_minutes_after_its_last_call()
    {
        var plan = Judge(Candidate(), Call(20, 300_000)).Value;

        Assert.Equal(Now.AddMinutes(30), plan.NextAt);
        Assert.False(plan.Due(Now));
        Assert.True(plan.Due(Now.AddMinutes(30)));
        Assert.Equal(300_000, plan.Context);
    }

    [Fact]
    public void A_cache_past_fifty_five_minutes_is_cold() =>
        Assert.Contains("cold", Judge(Candidate(), Call(55, 300_000)).Error);

    // Task cd7d1694: the scan traces a verdict only when its text changes, so a cold verdict must read the same on every
    // scan until the session makes a new call. It named "N minutes ago", which changed each scan and flooded the trace.
    [Fact]
    public void A_cold_verdict_reads_the_same_on_every_scan_until_a_new_call()
    {
        var candidate = Candidate();
        var last = Call(120, 300_000);
        var thisScan = KeepWarm.Judge(candidate, last, ResumeCompaction.HourCache, default, 0, false, Now, TimeZoneInfo.Utc).Error;
        var nextScan = KeepWarm.Judge(candidate, last, ResumeCompaction.HourCache, default, 0, false, Now.AddMinutes(1), TimeZoneInfo.Utc).Error;
        var newerCall = KeepWarm.Judge(candidate, Call(90, 300_000), ResumeCompaction.HourCache, default, 0, false, Now, TimeZoneInfo.Utc).Error;

        Assert.Equal("its cache is cold, its last call was at Sun 10:00", thisScan);
        Assert.Equal(thisScan, nextScan);
        Assert.NotEqual(thisScan, newerCall);
    }

    // Task f6fc30fc: a cache belongs to one Claude account. After a switch, a session whose last call was under the old
    // account is not kept warm, however recent the call; one that has called since is judged as before.
    [Fact]
    public void A_last_call_before_an_account_switch_is_not_kept_warm()
    {
        var switched = Now.AddMinutes(-5);
        var before = KeepWarm.Judge(Candidate(), Call(10, 300_000), ResumeCompaction.HourCache, default, 0, false, Now, TimeZoneInfo.Utc, switched);
        var after = KeepWarm.Judge(Candidate(), Call(2, 300_000), ResumeCompaction.HourCache, default, 0, false, Now, TimeZoneInfo.Utc, switched);

        Assert.Equal("its cache was the Claude account's before the switch at Sun 11:55", before.Error);
        Assert.True(after.IsSuccess);
    }

    [Fact]
    public void Only_the_one_hour_cache_is_kept() =>
        Assert.Contains("1-hour", Judge(Candidate(), Call(20, 300_000), life: ResumeCompaction.MinutesCache).Error);

    [Fact]
    public void A_transcript_with_no_call_is_not_kept() =>
        Assert.True(Judge(Candidate(), Maybe<UsageCall>.None).IsFailure);

    [Fact]
    public void A_miss_stops_the_session_until_its_next_real_turn() =>
        Assert.Contains("missed", Judge(Candidate(), Call(20, 300_000), missed: true).Error);

    // CacheLifeOf reads the lifetime from the newest call that wrote: a 1-hour write keeps it on the hour.
    [Fact]
    public void The_lifetime_comes_from_the_newest_write()
    {
        static string Line(long hour, long minutes) =>
            $$$"""{"type":"assistant","timestamp":"2026-11-29T11:40:00Z","requestId":"r","message":{"id":"m{{{hour}}}{{{minutes}}}","model":"claude-opus-5-5","usage":{"input_tokens":1,"cache_creation_input_tokens":{{{hour + minutes}}},"cache_read_input_tokens":9,"output_tokens":1,"cache_creation":{"ephemeral_1h_input_tokens":{{{hour}}},"ephemeral_5m_input_tokens":{{{minutes}}}""" + "}}}}";

        Assert.Equal(ResumeCompaction.HourCache, ResumeCompaction.CacheLifeOf([Line(0, 100), Line(100, 0)]));
        Assert.Equal(ResumeCompaction.MinutesCache, ResumeCompaction.CacheLifeOf([Line(100, 0), Line(0, 100)]));
    }

    // --- whether it pays ------------------------------------------------------------------------------------------

    [Fact]
    public void The_first_round_is_taken_as_15K_and_later_ones_as_measured()
    {
        Assert.Equal(KeepWarm.Points(15_000), Judge(Candidate(), Call(20, 300_000)).Value.RoundPoints, 9);
        Assert.Equal(KeepWarm.Points(1_200), Judge(Candidate(), Call(20, 300_000), measured: 1_200L).Value.RoundPoints, 9);
        // Later (it goes on past 97%) once the session has had a round, whatever that round measured.
        Assert.False(Judge(Candidate(), Call(20, 300_000)).Value.Later);
        Assert.True(Judge(Candidate(), Call(20, 300_000), measured: 15_000L).Value.Later);
    }

    // The cumulative limit: a session is kept while what its rounds cost since the ask, plus the next, stays within one
    // reload. A 300K session's reload is about 2.9 points and a measured 2K round about 0.02 (150 rounds); a 30K one's
    // about 0.24 and a 15K round 0.15, so it gets one round only.
    [Fact]
    public void Rounds_go_until_their_cost_would_pass_one_reload()
    {
        var candidate = Candidate(since: Now.AddHours(-20));
        int Rounds(long context, long measured) =>
            Enumerable.Range(0, 1000).TakeWhile(n => Judge(candidate, Call(20, context), measured, spent: n * KeepWarm.Points(measured)).IsSuccess).Count();

        Assert.InRange(Rounds(300_000, 2_000), 149, 150);
        Assert.Equal(1, Rounds(25_000, 15_000));
        Assert.Contains("passes a reload", Judge(candidate, Call(20, 300_000), 2_000L, spent: KeepWarm.Points(299_000)).Error);
    }

    // The user: "let the sessions that are waiting for longer than 24 hours or so lapse".
    [Fact]
    public void An_ask_lapses_48_hours_after_it_was_asked_on_a_weekday()
    {
        // Tuesday noon: lapses Thursday noon.
        var tuesday = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(tuesday.AddHours(48), KeepWarm.LapseOf(tuesday, TimeZoneInfo.Utc));
        // Judged on Sunday noon (Now): an ask from Friday noon lapses Sunday noon, moved to Monday, so it is still kept.
        Assert.True(Judge(Candidate(since: Now.AddDays(-2)), Call(20, 300_000), 2_000L).IsSuccess);
        // One from Thursday 11:00 would lapse on Saturday, so it moves to Monday too: still kept.
        Assert.True(Judge(Candidate(since: Now.AddDays(-3).AddHours(-1)), Call(20, 300_000), 2_000L).IsSuccess);
        // One from Wednesday noon lapsed on Friday noon, a weekday: gone.
        Assert.Contains("lapsed", Judge(Candidate(since: Now.AddDays(-4)), Call(20, 300_000), 2_000L).Error);
    }

    // The user, 2026-11-29: "maybe over the weekends?". A Friday-evening ask is still warm on Monday morning.
    [Fact]
    public void A_lapse_on_a_weekend_moves_to_monday_noon()
    {
        var fridayEvening = new DateTimeOffset(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);
        var mondayNoon = new DateTimeOffset(2026, 11, 30, KeepWarm.MondayHour, 0, 0, TimeSpan.Zero);
        Assert.Equal(mondayNoon, KeepWarm.LapseOf(fridayEvening, TimeZoneInfo.Utc));
        Assert.Equal(mondayNoon, KeepWarm.LapseOf(fridayEvening.AddHours(-30), TimeZoneInfo.Utc));
    }

    // Work held behind the cap has no such lapse: it is judged one round at a time while the hold lasts.
    [Fact]
    public void A_long_hold_does_not_lapse() =>
        Assert.True(Judge(Candidate(since: Now.AddDays(-2), asked: false), Call(20, 300_000), 2_000L).IsSuccess);

    // Under about 15K of context the first round alone costs more than a reload: never kept.
    [Fact]
    public void A_small_session_never_pays_for_its_first_round()
    {
        Assert.True(Judge(Candidate(), Call(20, 10_000)).IsFailure);
        Assert.True(Judge(Candidate(), Call(20, 16_000)).IsSuccess);
    }

    // A held session is judged the same way, its rounds counted from the start of its hold.
    [Fact]
    public void Rounds_count_from_the_wait_and_by_task()
    {
        var candidate = Candidate(since: Now.AddHours(-2), asked: false);
        KeepWarmRound[] rounds =
        [
            new(candidate.TaskId, "s1", Now.AddHours(-3), 1.0),
            new(candidate.TaskId, "copy", Now.AddHours(-1), 0.5),
            new(Guid.NewGuid(), "other", Now.AddMinutes(-30), 2.0),
        ];

        Assert.Equal(0.5, KeepWarm.SpentOn(rounds, candidate), 9);
    }

    // --- the budget -----------------------------------------------------------------------------------------------

    static UsageReading Reading(double used, string status = "allowed", string week = "allowed") =>
        new(new UsageWindow(used, Now.AddHours(2), status, Now.AddMinutes(-5)), new UsageWindow(0.3, Now.AddDays(3), week, Now.AddMinutes(-5)));

    [Fact]
    public void A_round_goes_while_the_budget_has_room() =>
        Assert.True(KeepWarm.MayCall(Reading(0.5), 4.0, 0.5, Now).IsSuccess);

    [Fact]
    public void An_exhausted_budget_stops_every_round() =>
        Assert.Contains("budget", KeepWarm.MayCall(Reading(0.5), 4.9, 0.15, Now).Error);

    // A session's first round waits from 97% on; its later rounds go on until the window is full (task d0b73b28: on
    // 2026-11-30 the stop let a waiting session go cold two hours before the reset, for want of a 0.02-point ping).
    [Theory]
    [InlineData(0.97)]
    [InlineData(0.99)]
    public void A_first_round_waits_at_97_percent_or_more(double used) =>
        Assert.Contains("only a session's later rounds go", KeepWarm.MayCall(Reading(used), 0, KeepWarm.Points(KeepWarm.FirstRound), Now).Error);

    // Later regardless of its estimate: after a resume's first round (measured about 15K written) the next is estimated
    // at that, though it writes about 550 (review of the branch).
    [Theory]
    [InlineData(0.97, KeepWarm.LaterRound)]
    [InlineData(0.99, KeepWarm.LaterRound)]
    [InlineData(0.97, KeepWarm.FirstRound)]
    public void A_later_round_goes_on_past_97_percent(double used, long tokens) =>
        Assert.True(KeepWarm.MayCall(Reading(used), 0, KeepWarm.Points(tokens), Now, later: true).IsSuccess);

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.995)]
    public void No_round_at_all_once_the_window_is_full(double used) =>
        Assert.Contains("five-hour window is at 100%", KeepWarm.MayCall(Reading(used), 0, 0.005, Now, later: true).Error);

    [Fact]
    public void Past_97_percent_the_budget_still_counts() =>
        Assert.Contains("budget", KeepWarm.MayCall(Reading(0.98), 4.99, 0.02, Now, later: true).Error);

    [Fact]
    public void Just_under_97_percent_a_round_still_goes() =>
        Assert.True(KeepWarm.MayCall(Reading(0.96), 0, 0.01, Now).IsSuccess);

    [Fact]
    public void None_while_a_window_is_limited()
    {
        Assert.Contains("limited", KeepWarm.MayCall(Reading(1.0, status: "rejected"), 0, 0.01, Now).Error);
        Assert.Contains("weekly", KeepWarm.MayCall(Reading(0.2, week: "rejected"), 0, 0.01, Now).Error);
    }

    [Fact]
    public void Without_a_reading_only_the_budget_counts() =>
        Assert.True(KeepWarm.MayCall(null, 0, 0.15, Now).IsSuccess);

    [Fact]
    public void The_window_starts_five_hours_before_its_reset_or_five_hours_ago()
    {
        Assert.Equal(Now.AddHours(-3), KeepWarm.WindowStart(Reading(0.5), Now));
        Assert.Equal(Now.AddHours(-5), KeepWarm.WindowStart(null, Now));
        Assert.Equal(Now.AddHours(-2), KeepWarm.WindowStart(Reading(0.5), Now.AddHours(3)));
    }

    [Fact]
    public void The_budget_counts_only_this_windows_rounds()
    {
        KeepWarmRound[] rounds = [new(Guid.NewGuid(), "a", Now.AddHours(-4), 3.0), new(Guid.NewGuid(), "b", Now.AddHours(-1), 0.2)];

        Assert.Equal(0.2, KeepWarm.Spent(rounds, KeepWarm.WindowStart(Reading(0.5), Now)), 9);
    }

    // When the budget cannot cover every round, the biggest reload goes first.
    [Fact]
    public void The_biggest_reload_goes_first()
    {
        var small = Judge(Candidate(), Call(50, 100_000)).Value;
        var big = Judge(Candidate(), Call(50, 400_000)).Value;
        var middle = Judge(Candidate(), Call(50, 250_000)).Value;

        Assert.Equal([400_000L, 250_000L, 100_000L], KeepWarm.ByReload([small, big, middle]).Select(p => p.Context));
    }

    // --- a miss ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_reply_that_read_less_than_half_its_prompt_missed()
    {
        Assert.False(KeepWarm.Missed(Call(0, 300_000, written: 800)));
        Assert.True(KeepWarm.Missed(Call(0, 300_000, written: 290_000)));
    }

    // --- the road -------------------------------------------------------------------------------------------------

    static ClaudeAgent Listed(bool background = true, bool busy = false) => new("s1", "s1", @"E:\repos\X", background, busy, "");

    [Fact]
    public void A_session_not_listed_is_resumed_for_its_round() =>
        Assert.Equal(KeepWarmRoad.Resume, KeepWarm.RoadOf(Maybe<ClaudeAgent>.None, () => false, () => false).Value);

    [Fact]
    public void An_idle_background_session_with_a_live_waiter_and_an_empty_inbox_is_reached_through_it() =>
        Assert.Equal(KeepWarmRoad.Inbox, KeepWarm.RoadOf(Listed(), () => true, () => true).Value);

    // Review of the branch: an interactive session (a VS Code panel, a terminal) is never kept warm, the user would see it.
    [Fact]
    public void An_interactive_session_gets_no_round() =>
        Assert.Contains("window", KeepWarm.RoadOf(Listed(background: false), () => true, () => true).Error);

    [Fact]
    public void A_busy_session_or_a_waiting_inbox_gets_no_round()
    {
        Assert.True(KeepWarm.RoadOf(Listed(busy: true), () => true, () => true).IsFailure);
        Assert.True(KeepWarm.RoadOf(Listed(), () => true, () => false).IsFailure);
    }

    // Task 81f679fe: after Claude Code restarted its background sessions (a self-update), an idle session had no waiter, and
    // every round was refused until its cache went cold. It is now stopped and resumed for the round.
    [Fact]
    public void An_idle_background_session_without_a_live_waiter_is_restarted_for_its_round() =>
        Assert.Equal(KeepWarmRoad.Restart, KeepWarm.RoadOf(Listed(), () => false, () => true).Value);

    // Its inbox belongs to CommentWaker's stranded retry, which restarts the session with what waits there.
    [Fact]
    public void A_session_without_a_waiter_and_a_message_in_its_inbox_gets_no_round() =>
        Assert.Contains("inbox", KeepWarm.RoadOf(Listed(), () => false, () => false).Error);

    // Task 81fda3d1: Claude Code's daemon retired idle background sessions for low memory, and some stayed listed with no
    // pid. Each was refused as if busy until its cache went cold. It runs nothing, so it is stopped and resumed, even with
    // a waiter Deskbar still counts as alive (that waiter's process is gone with the session's).
    [Fact]
    public void A_background_session_listed_without_a_process_is_restarted_for_its_round()
    {
        var retired = Listed() with { HasProcess = false };
        Assert.Equal(KeepWarmRoad.Restart, KeepWarm.RoadOf(retired, () => false, () => true).Value);
        Assert.Equal(KeepWarmRoad.Restart, KeepWarm.RoadOf(retired, () => true, () => true).Value);
        // A stale busy flag on a row with no process does not make it busy: nothing runs a turn.
        Assert.Equal(KeepWarmRoad.Restart, KeepWarm.RoadOf(Listed(busy: true) with { HasProcess = false }, () => true, () => true).Value);
        // Its inbox is still CommentWaker's.
        Assert.Contains("inbox", KeepWarm.RoadOf(retired, () => true, () => false).Error);
    }

    // A window's session is never restarted for a round either: the stop would close what the user reads.
    [Fact]
    public void An_interactive_session_without_a_waiter_gets_no_round() =>
        Assert.Contains("window", KeepWarm.RoadOf(Listed(background: false), () => false, () => true).Error);

    // --- the marked message ---------------------------------------------------------------------------------------

    [Fact]
    public void The_message_is_deskbars_names_its_task_and_is_told_from_work()
    {
        var id = Guid.NewGuid();
        var message = SessionBriefing.KeepWarm(id);
        var wrapped = "<task-notification>\n<summary>Deskbar</summary>\n</task-notification>\n" + message;

        Assert.True(SessionBriefing.OnlyKeepWarm(message));
        Assert.True(SessionBriefing.OnlyKeepWarm(wrapped));
        Assert.False(SessionBriefing.FromTheUser(message));
        Assert.Equal(id.ToString()[..8], SessionBriefing.TaskNamedIn(message).Value);
        Assert.False(SessionBriefing.OnlyKeepWarm("carry on"));
        // Joined in one wake with the user's comment, it is work.
        Assert.False(SessionBriefing.OnlyKeepWarm(message + "\n\nDeskbar: the user commented on your task 12345678 \"t\":\n\nhi"));
    }

    // --- the desk -------------------------------------------------------------------------------------------------

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void A_resumed_round_knows_its_session_start_and_its_fork()
    {
        var desk = new KeepWarmDesk();
        desk.Begin(new KeepWarmDesk.Call(Guid.NewGuid(), "s1", @"E:\repos\X", Resumed: true, Now));

        Assert.True(desk.Starting("s1", "resume", @"E:\repos\X", Same));
        Assert.True(desk.Starting("fresh", "fork", @"e:\repos\x", Same));
        Assert.False(desk.Starting("fresh", "fork", @"E:\repos\Y", Same));
        Assert.False(desk.Starting("fresh", "startup", @"E:\repos\X", Same));

        desk.End();
        Assert.False(desk.Starting("s1", "resume", @"E:\repos\X", Same));
    }

    [Fact]
    public void A_marked_prompt_under_a_new_id_is_the_copy_and_holds_its_waiter()
    {
        var desk = new KeepWarmDesk();
        desk.Begin(new KeepWarmDesk.Call(Guid.NewGuid(), "s1", @"E:\repos\X", Resumed: true, Now));

        desk.Prompted("copy-id");

        Assert.True(desk.InFlight.Value.Names("copy-id"));
        Assert.True(desk.InTurn("copy-id"));
        Assert.True(desk.HoldsWaiter("copy-id"));
        // Its later SessionStart (a second one) is the round's too; another fork no longer is.
        Assert.True(desk.Starting("copy-id", "fork", @"E:\repos\X", Same));
        Assert.False(desk.Starting("other", "fork", @"E:\repos\X", Same));
    }

    [Fact]
    public void A_round_through_the_inbox_keeps_its_waiter()
    {
        var desk = new KeepWarmDesk();
        desk.Begin(new KeepWarmDesk.Call(Guid.NewGuid(), "s1", @"E:\repos\X", Resumed: false, Now));

        desk.Prompted("s1");

        Assert.True(desk.InTurn("s1"));
        Assert.False(desk.HoldsWaiter("s1"));
        Assert.False(desk.Starting("s1", "resume", @"E:\repos\X", Same));
    }

    [Fact]
    public void The_reply_is_told_once_per_round_turn_and_a_real_prompt_ends_the_mark()
    {
        var desk = new KeepWarmDesk();
        var heard = new List<string>();
        using var _ = desk.Replied.Subscribe(heard.Add);

        desk.Stopped("s1");
        desk.Prompted("s1");
        desk.Stopped("s1");
        desk.RealTurn("s1");
        desk.Stopped("s1");

        Assert.Equal(["s1"], heard);
        Assert.False(desk.InTurn("s1"));
    }

    // Review of the branch: a resumed round's copy must not be adopted into a task of its own before the round claims it.
    [Fact]
    public void A_resumed_round_holds_adoption_in_its_folder_until_it_ends()
    {
        var desk = new KeepWarmDesk();
        Assert.False(desk.HoldsAdoptionIn(@"E:\repos\X", Same));

        desk.Begin(new KeepWarmDesk.Call(Guid.NewGuid(), "s1", @"E:\repos\X", Resumed: true, Now));
        Assert.True(desk.HoldsAdoptionIn(@"e:\repos\x", Same));
        Assert.False(desk.HoldsAdoptionIn(@"E:\repos\Y", Same));

        desk.End();
        Assert.False(desk.HoldsAdoptionIn(@"E:\repos\X", Same));
        desk.Begin(new KeepWarmDesk.Call(Guid.NewGuid(), "s1", @"E:\repos\X", Resumed: false, Now));
        Assert.False(desk.HoldsAdoptionIn(@"E:\repos\X", Same));
    }

    [Fact]
    public void The_copy_is_named_by_its_short_id_too()
    {
        var call = new KeepWarmDesk.Call(Guid.NewGuid(), "s1-full", @"E:\repos\X", Resumed: true, Now) { Copy = "abcd1234" };

        Assert.True(call.Names("abcd1234-5678"));
        Assert.True(call.Names("s1-full"));
        Assert.False(call.Names("s1"));
    }

    // Deskbar-reports #32: warming a session the user ended would wake it.
    [Fact]
    public void A_latest_session_the_user_ended_is_not_a_candidate()
    {
        var ended = Session("s1") with { Ended = Now.AddMinutes(-30), EndedByUserAt = Now.AddMinutes(-30) };
        var task = Task(TaskStatus.WaitingOnYou, "merge it?", ended) with { WaitingSince = Now.AddHours(-1) };

        Assert.Empty(KeepWarm.Candidates(new TaskBoard([task]), NoneHeld));
    }

    // Deskbar-reports #32 (WaitingAtStart): a session waiting on a question at its start, listed with no pid and no transcript,
    // is never warmed: a round resumes it, and the resume stops at the same question. The same task is a candidate when
    // the session has begun (an ordinary finished one listed with no pid), as before.
    [Fact]
    public void A_task_whose_session_waits_at_its_start_is_no_candidate()
    {
        var task = Asking(Now.AddHours(-1));
        IReadOnlyCollection<ClaudeAgent> listed = [new ClaudeAgent("s1", "s1", @"E:\repos\X", true, false, "") { HasProcess = false }];

        Assert.Empty(KeepWarm.Candidates(new TaskBoard([task]), NoneHeld, listed, unbegun: _ => true));
        Assert.Single(KeepWarm.Candidates(new TaskBoard([task]), NoneHeld, listed, unbegun: _ => false));
    }

    // Claude Code cleans old transcripts up: a row older than a week with no transcript is a finished session, which is
    // still a candidate as before (WaitingAtStart.Recent).
    [Fact]
    public void A_week_old_row_with_no_transcript_is_still_a_candidate()
    {
        var task = Asking(Now.AddHours(-1));
        IReadOnlyCollection<ClaudeAgent> listed =
            [new ClaudeAgent("s1", "s1", @"E:\repos\X", true, false, "") { HasProcess = false, StartedAt = Maybe.From(Now.AddDays(-8)) }];

        Assert.Single(KeepWarm.Candidates(new TaskBoard([task]), NoneHeld, listed, unbegun: _ => true, now: Now));
    }

    // remote sessions step 3
    [Fact]
    public void A_latest_session_on_the_paired_server_is_not_a_candidate()
    {
        var plain = Asking(Now.AddHours(-1));
        var hosted = plain with { Sessions = [Session("s1") with { Host = Guid.NewGuid() }] };

        Assert.Single(KeepWarm.Candidates(new TaskBoard([plain]), NoneHeld));
        Assert.Empty(KeepWarm.Candidates(new TaskBoard([hosted]), NoneHeld));
    }

    // remote sessions step 5, part B ("this PC decides"): a hosted session is a candidate once its server can take a round
    // and has sent the facts to judge it by, and not otherwise.
    [Fact]
    public void A_hosted_session_is_a_candidate_only_when_its_server_can_warm_it()
    {
        var hosted = Asking(Now.AddHours(-1)) with { Sessions = [Session("s1") with { Host = Guid.NewGuid() }] };

        Assert.Equal("s1", Assert.Single(KeepWarm.Candidates(new TaskBoard([hosted]), NoneHeld, hostedWarmable: _ => true)).Session.Id);
        Assert.Empty(KeepWarm.Candidates(new TaskBoard([hosted]), NoneHeld, hostedWarmable: _ => false));
    }
}
