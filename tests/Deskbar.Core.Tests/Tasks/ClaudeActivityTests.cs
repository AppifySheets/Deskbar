using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// WORKING OR IDLE (task 10b49554): which listed sessions the tasks panel shows working, from `claude agents --json`.
// ClaudeActivity's header has the rule: busy with the turn in flight, past the resume grace (the first list trusted at
// once), held for two quiet lists before it shows idle, and gone at once once it leaves the list.
public sealed class ClaudeActivityTests
{
    static readonly DateTimeOffset t0 = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    static DateTimeOffset At(int seconds) => t0.AddSeconds(seconds);

    static ClaudeAgent Agent(string id, bool busy, string? state = null) =>
        new(id, Maybe<string>.None, @"C:\repos\TaskSpaces", Background: state is not null, busy, "")
        {
            State = state is null ? Maybe<string>.None : Maybe<string>.From(state),
        };

    [Fact]
    public void Nothing_works_before_the_first_list() =>
        Assert.Empty(ClaudeActivity.None.Working);

    [Fact]
    public void A_busy_session_in_the_first_list_works_at_once()
    {
        var activity = ClaudeActivity.None.Next([Agent("s1", busy: true), Agent("s2", busy: false)], At(0));

        Assert.Equal(["s1"], activity.Working);
    }

    // A session that ended its turn and only waits on its own job (a PR watch) is listed busy, state "done": idle.
    [Fact]
    public void A_busy_session_whose_turn_is_over_is_idle()
    {
        var activity = ClaudeActivity.None.Next(
            [Agent("watching", busy: true, state: "done"), Agent("asked", busy: true, state: "blocked"), Agent("turn", busy: true, state: "working")],
            At(0));

        Assert.Equal(["turn"], activity.Working);
    }

    // A session that appears after the first list reports busy for up to 30 seconds after a resume while idle (measured):
    // its busy counts only once it has been listed that long.
    [Fact]
    public void A_session_new_after_the_first_list_works_only_after_the_grace()
    {
        var first = ClaudeActivity.None.Next([], At(0));

        var joined = first.Next([Agent("s1", busy: true)], At(15));
        Assert.Empty(joined.Working);

        var inside = joined.Next([Agent("s1", busy: true)], At(30));
        Assert.Empty(inside.Working);

        var past = inside.Next([Agent("s1", busy: true)], At(45));
        Assert.Equal(["s1"], past.Working);
    }

    // A prompt the hooks reported (TaskService.TurnsStarted) proves a turn runs: a session just started with one shows
    // working at once instead of after the grace. A prompt from long before it was listed does not.
    [Fact]
    public void A_prompt_waives_the_grace()
    {
        var first = ClaudeActivity.None.Next([], At(0));
        var prompts = new Dictionary<string, DateTimeOffset> { ["fresh"] = At(10), ["old"] = At(-60) };

        var joined = first.Next([Agent("fresh", busy: true), Agent("old", busy: true)], At(15), prompts);

        Assert.Equal(["fresh"], joined.Working);
    }

    // Task 94b4a204: a comment resumed a session at 23:53:43 and the page said "Session ended" at 23:53:50, the list not
    // read since the resume. A turn the hooks saw begin after the last list (less one poll's slack) and not stopped since
    // counts; one from before that, or one its Stop hook ended, does not, so a session that died mid-turn lapses back to
    // the list's word once a list read a poll after its prompt still lacks it.
    [Fact]
    public void A_turn_begun_since_the_last_list_is_known_before_the_list_shows_it()
    {
        var activity = ClaudeActivity.None.Next([], At(0)).Next([], At(15));
        var prompts = new Dictionary<string, DateTimeOffset>
        {
            ["resumed"] = At(20), ["edge"] = At(0), ["stale"] = At(-1), ["stopped"] = At(18), ["never"] = At(-600),
        };
        var stops = new Dictionary<string, DateTimeOffset> { ["stopped"] = At(25) };

        var now = At(26);

        Assert.True(activity.TurnBeganSinceList("resumed", prompts, stops, now));
        Assert.True(activity.TurnBeganSinceList("edge", prompts, stops, now));
        Assert.False(activity.TurnBeganSinceList("stale", prompts, stops, now));
        Assert.False(activity.TurnBeganSinceList("stopped", prompts, stops, now));
        Assert.False(activity.TurnBeganSinceList("never", prompts, stops, now));
        Assert.False(activity.TurnBeganSinceList("unknown", prompts, stops, now));
        // The next list without it: the prompt at 20 is now more than a poll older than the list at 40.
        Assert.False(activity.Next([], At(40)).TurnBeganSinceList("resumed", prompts, stops, At(41)));
        // No list for StaleAfter (`claude` could not be read): the claim lapses rather than holding until lists return.
        Assert.False(activity.TurnBeganSinceList("resumed", prompts, stops, At(15) + ClaudeActivity.StaleAfter));
    }

    // Task c33113c5: a session whose turn ended with a background watch of its own still running stayed listed
    // busy/WORKING for over an hour, and its page said "Claude is working". Its Stop hook, later than its last prompt,
    // says the turn is over: after the usual hold it shows idle while the list still says working.
    [Fact]
    public void A_stop_hook_after_the_last_prompt_overrules_a_working_row()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["watching"] = At(-120), ["turn"] = At(-60) };
        var stops = new Dictionary<string, DateTimeOffset> { ["watching"] = At(-30) };
        var list = new[] { Agent("watching", busy: true, state: "working"), Agent("turn", busy: true, state: "working") };

        var first = ClaudeActivity.None.Next(list, At(0), prompts, stops);

        Assert.Equal(["turn"], first.Working);
    }

    // The hold still applies: a session shown working turns idle two quiet lists after its Stop, so a Stop followed at
    // once by a waiter's prompt does not flicker the line to idle.
    [Fact]
    public void A_stop_hook_turns_a_working_session_idle_after_the_hold()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["s1"] = At(-60) };
        var list = new[] { Agent("s1", busy: true, state: "working") };
        var working = ClaudeActivity.None.Next(list, At(0), prompts, new Dictionary<string, DateTimeOffset>());
        var stops = new Dictionary<string, DateTimeOffset> { ["s1"] = At(5) };

        var oneQuiet = working.Next(list, At(15), prompts, stops);
        Assert.Equal(["s1"], oneQuiet.Working);

        var twoQuiet = oneQuiet.Next(list, At(30), prompts, stops);
        Assert.Empty(twoQuiet.Working);
    }

    // A prompt after the Stop (a comment, a wake, the job's own notice) starts a new turn: working again.
    [Fact]
    public void A_prompt_after_the_stop_hook_counts_as_working_again()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["s1"] = At(10) };
        var stops = new Dictionary<string, DateTimeOffset> { ["s1"] = At(5) };

        var activity = ClaudeActivity.None.Next([Agent("s1", busy: true, state: "working")], At(15), prompts, stops);

        Assert.Equal(["s1"], activity.Working);
    }

    // A Stop with no prompt heard since Deskbar started ends the turn too (ClaudeRunning.TurnEndedByHook), with or without
    // a prompt map, and the restart after a gap in the lists keeps the Stop hooks' word.
    [Fact]
    public void A_stop_with_no_prompt_heard_ends_the_turn_and_survives_a_gap()
    {
        var stops = new Dictionary<string, DateTimeOffset> { ["s1"] = At(-5) };
        var list = new[] { Agent("s1", busy: true, state: "working") };

        Assert.Empty(ClaudeActivity.None.Next(list, At(0), null, stops).Working);
        Assert.Empty(ClaudeActivity.None.Next(list, At(0), new Dictionary<string, DateTimeOffset>(), stops).Working);

        var before = ClaudeActivity.None.Next(list, At(0));
        Assert.Equal(["s1"], before.Working);
        Assert.Empty(before.Next(list, At(0) + ClaudeActivity.StaleAfter, null, stops).Working);
    }

    // Deskbar task a4094a85: a session that handed its work to a background subagent ended its turn (Stop hook after its
    // last prompt), and its subagent is still out. Work is being done: it stays working, poll after poll, past the hold,
    // and it is working through its agents alone.
    [Fact]
    public void A_session_whose_turn_ended_with_a_subagent_out_stays_working()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["s1"] = At(-60) };
        var stops = new Dictionary<string, DateTimeOffset> { ["s1"] = At(-30) };
        var list = new[] { Agent("s1", busy: true, state: "working") };
        var agentsOut = new HashSet<string> { "s1" };

        var activity = ClaudeActivity.None.Next(list, At(0), prompts, stops, agentsOut);
        for (var poll = 1; poll <= 5; poll++)
        {
            Assert.Equal(["s1"], activity.Working);
            Assert.Equal(["s1"], activity.ThroughAgents);
            activity = activity.Next(list, At(15 * poll), prompts, stops, agentsOut);
        }
        Assert.Equal(["s1"], activity.Working);
    }

    // A subagent out counts only while the list shows the session busy with a process: a row listed idle, or one with no
    // process left to run the subagent, is not working by it.
    [Fact]
    public void A_subagent_out_does_not_count_without_a_process_or_while_listed_idle()
    {
        var agentsOut = new HashSet<string> { "idle", "gone" };
        var list = new[] { Agent("idle", busy: false), Agent("gone", busy: true, state: "done") with { HasProcess = false } };

        var activity = ClaudeActivity.None.Next(list, At(0), null, null, agentsOut);

        Assert.Empty(activity.Working);
        Assert.Empty(activity.ThroughAgents);
    }

    // Once its subagents have reported back and its own turn is over, the session turns idle after the usual hold.
    [Fact]
    public void A_session_turns_idle_after_the_hold_once_its_subagents_reported()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["s1"] = At(-60) };
        var stops = new Dictionary<string, DateTimeOffset> { ["s1"] = At(-30) };
        var list = new[] { Agent("s1", busy: true, state: "working") };
        var working = ClaudeActivity.None.Next(list, At(0), prompts, stops, new HashSet<string> { "s1" });
        var none = new HashSet<string>();

        var oneQuiet = working.Next(list, At(15), prompts, stops, none);
        Assert.Equal(["s1"], oneQuiet.Working);
        Assert.Empty(oneQuiet.ThroughAgents);

        Assert.Empty(oneQuiet.Next(list, At(30), prompts, stops, none).Working);
    }

    // The 2026-12-01 case with the new input present: a session whose turn ended with only a Monitor or a background
    // command of its own has no subagent out, so its Stop hook still makes it idle after the hold.
    [Fact]
    public void A_stop_hook_with_only_a_monitor_or_command_out_stays_idle()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["watching"] = At(-120) };
        var stops = new Dictionary<string, DateTimeOffset> { ["watching"] = At(-30) };
        var list = new[] { Agent("watching", busy: true, state: "working") };

        Assert.Empty(ClaudeActivity.None.Next(list, At(0), prompts, stops, new HashSet<string>()).Working);
    }

    // A session in a turn of its own while a subagent is out works by its turn, not by its agents alone.
    [Fact]
    public void ThroughAgents_holds_only_sessions_working_by_their_agents()
    {
        var prompts = new Dictionary<string, DateTimeOffset> { ["turn"] = At(-10), ["agents"] = At(-60) };
        var stops = new Dictionary<string, DateTimeOffset> { ["agents"] = At(-30) };
        var list = new[] { Agent("turn", busy: true, state: "working"), Agent("agents", busy: true, state: "working") };

        var activity = ClaudeActivity.None.Next(list, At(0), prompts, stops, new HashSet<string> { "turn", "agents" });

        Assert.Equal(["agents", "turn"], activity.Working.Order());
        Assert.Equal(["agents"], activity.ThroughAgents);
    }

    // A gap in the lists (the feature off, `claude` unreadable) starts the record over, as at a Deskbar start: the next
    // list is trusted at once, and nothing working before the gap is held.
    [Fact]
    public void A_gap_in_the_lists_starts_over()
    {
        var before = ClaudeActivity.None.Next([Agent("s1", busy: true)], At(0));

        var after = before.Next([Agent("s1", busy: false), Agent("s2", busy: true)], At(0) + ClaudeActivity.StaleAfter);

        Assert.Equal(["s2"], after.Working);
    }

    // One quiet list keeps a working session working; the second in a row shows it idle, so a line does not jump parts on
    // one quiet poll.
    [Fact]
    public void A_working_session_shows_idle_only_after_two_quiet_lists_in_a_row()
    {
        var working = ClaudeActivity.None.Next([Agent("s1", busy: true)], At(0));

        var oneQuiet = working.Next([Agent("s1", busy: false)], At(15));
        Assert.Equal(["s1"], oneQuiet.Working);

        var twoQuiet = oneQuiet.Next([Agent("s1", busy: false)], At(30));
        Assert.Empty(twoQuiet.Working);
    }

    // Busy again between the two quiet lists starts the count over.
    [Fact]
    public void Busy_again_starts_the_quiet_count_over()
    {
        var activity = ClaudeActivity.None.Next([Agent("s1", busy: true)], At(0))
            .Next([Agent("s1", busy: false)], At(15))
            .Next([Agent("s1", busy: true)], At(30))
            .Next([Agent("s1", busy: false)], At(45));

        Assert.Equal(["s1"], activity.Working);
        Assert.Empty(activity.Next([Agent("s1", busy: false)], At(60)).Working);
    }

    // An idle session never shows working on a quiet list: the hold is only for one that was working.
    [Fact]
    public void An_idle_session_stays_idle()
    {
        var activity = ClaudeActivity.None.Next([Agent("s1", busy: false)], At(0)).Next([Agent("s1", busy: false)], At(15));

        Assert.Empty(activity.Working);
    }

    [Fact]
    public void A_session_that_leaves_the_list_stops_working_at_once()
    {
        var activity = ClaudeActivity.None.Next([Agent("s1", busy: true)], At(0)).Next([], At(15));

        Assert.Empty(activity.Working);
        Assert.Empty(activity.FirstSeen);
    }

    // The count a task's halos and its part of the block read: live sessions only.
    [Fact]
    public void A_tasks_working_count_takes_only_its_live_sessions()
    {
        var activity = ClaudeActivity.None.Next([Agent("live", busy: true), Agent("ended", busy: true)], At(0));
        var created = TaskBoard.Empty.Create("Tasks redesign", Maybe<Guid>.None,
            new TaskSession("live", @"C:\repos\TaskSpaces", t0, Maybe<DateTimeOffset>.None), t0, Guid.NewGuid()).Value.Task;
        var task = created with
        {
            Sessions = [.. created.Sessions, new TaskSession("ended", @"C:\repos\TaskSpaces", t0, Maybe<DateTimeOffset>.From(t0))],
        };

        Assert.Equal(1, activity.WorkingCount(task));
    }
}
