using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task 9a55bc0f: a resume with a prompt that never starts its turn is noticed and said (ResumeLanding).
public class ResumeLandingTests
{
    static readonly DateTimeOffset Resumed = new(2026, 12, 14, 21, 25, 45, TimeSpan.Zero);
    const string Id = "abf8f8cc-ef8b-4c29-ade3-02b93cda7122";

    static ClaudeAgent Row(bool busy = false, bool waiting = false) =>
        new(Id, Maybe.From("abf8f8cc"), @"E:\repos\app", true, busy, "A task") { HasProcess = true, Waiting = waiting };

    // The end of `claude logs abf8f8cc` on 2026-12-14, colours and erase-line codes kept, emails replaced.
    const string AccountScreen =
        "\u001b[K\u001b[38;2;153;153;153m\n✻ Sautéed for 4s · done Monday 11:53 PM\u001b[K\u001b[38;2;255;193;7m\n" +
        "▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔\u001b[m  \u001b[38;2;255;193;7m\u001b[1mThis session belongs to another account\u001b[m\u001b[K\n\u001b[K\n" +
        "  \u001b[38;2;153;153;153mStarted as    \u001b[ma@example.com\u001b[K\n" +
        "  \u001b[38;2;153;153;153mLogged in as  \u001b[mb@example.com (Org)\u001b[K\n\u001b[K\n" +
        "  \u001b[38;2;177;185;249m❯ Exit Claude Code\u001b[K\u001b[m\n    Change login\u001b[K\n\u001b[K\n" +
        "  \u001b[38;2;153;153;153menter to confirm · esc to exit\u001b[K\u001b[168C\u001b[m";

    [Fact]
    public void A_turn_started_or_ended_after_the_resume_is_a_landing() =>
        Assert.Equal((true, true), (ResumeLanding.Landed(Resumed, [Resumed.AddSeconds(2)]), ResumeLanding.Landed(Resumed, [Resumed.AddHours(-2), Resumed.AddSeconds(40)])));

    [Fact]
    public void A_prompt_hook_heard_before_the_answer_still_counts() =>
        // Issued at 21:25:45; the hook at 21:25:46 came before the resume's own answer (21:25:47): it is after the issue.
        Assert.True(ResumeLanding.Landed(Resumed, [Resumed.AddSeconds(1)]));

    [Fact]
    public void Turns_from_before_the_resume_or_none_are_not() =>
        Assert.Equal((false, false), (ResumeLanding.Landed(Resumed, [Resumed.AddHours(-2)]), ResumeLanding.Landed(Resumed, [])));

    [Fact]
    public void A_resume_is_looked_at_only_after_the_wait() =>
        Assert.Equal((false, true), (ResumeLanding.Due(Resumed, Resumed + ResumeLanding.Wait - TimeSpan.FromSeconds(1)), ResumeLanding.Due(Resumed, Resumed + ResumeLanding.Wait)));

    [Fact]
    public void A_session_on_a_dialog_is_the_stuck_row_before_an_idle_one() =>
        Assert.Equal("dialog", ResumeLanding.Stuck([Row() with { Name = "idle" }, Row(waiting: true) with { Name = "dialog" }]).Map(row => row.Name).GetValueOrDefault(""));

    [Fact]
    public void An_idle_session_with_a_process_is_stuck() =>
        Assert.True(ResumeLanding.Stuck([Row()]).HasValue);

    [Fact]
    public void Any_working_row_of_the_task_means_not_stuck() =>
        // A copy the resume started works while the old row sits idle.
        Assert.True(ResumeLanding.Stuck([Row(), Row(busy: true) with { SessionId = "copy" }]).HasNoValue);

    [Fact]
    public void Rows_without_a_process_or_no_rows_are_not_stuck() =>
        Assert.Equal((false, false), (ResumeLanding.Stuck([Row() with { HasProcess = false }]).HasValue, ResumeLanding.Stuck([]).HasValue));

    [Fact]
    public void The_account_picker_is_recognised_through_the_colour_codes() =>
        Assert.Equal(ScreenWait.OtherAccount, ResumeLanding.ScreenQuestion(AccountScreen));

    [Fact]
    public void Another_picker_is_recognised_by_its_footer() =>
        Assert.Equal(ScreenWait.Picker, ResumeLanding.ScreenQuestion("  Resume from summary?\n  ❯ Yes\n    No\n  Enter to confirm · Esc to cancel\n"));

    [Fact]
    public void A_plain_prompt_is_no_picker() =>
        Assert.Equal(ScreenWait.Unknown, ResumeLanding.ScreenQuestion("● OK\n\n✻ Sautéed for 4s\n❯ \n  ? for shortcuts\n"));

    [Fact]
    public void A_picker_long_scrolled_away_does_not_count() =>
        Assert.Equal(ScreenWait.Unknown, ResumeLanding.ScreenQuestion(AccountScreen + "\n" + string.Join("\n", Enumerable.Range(0, 40).Select(i => $"● line {i}"))));

    [Fact]
    public void Plain_lines_lose_the_escapes_and_the_blank_lines() =>
        Assert.Equal(["  Started as    a@example.com"], ResumeLanding.PlainLines("\u001b[K\n  \u001b[38;2;153;153;153mStarted as    \u001b[ma@example.com\u001b[K\n\u001b[K\n"));

    [Fact]
    public void The_account_note_says_what_to_pick() =>
        Assert.Contains("pick Continue", ResumeLanding.Note(ScreenWait.OtherAccount));
    // Deskbar task 02a17107: a message handed to a live waiter, and a hosted session's, are said the same way.

    [Fact]
    public void A_hand_over_note_says_the_message_reached_the_session() =>
        Assert.StartsWith("Deskbar's message reached the session, but it has not started a turn: Claude Code is asking which account",
            ResumeLanding.Note(ScreenWait.OtherAccount, LandingRoad.Handover, Maybe<string>.None));

    [Fact]
    public void A_hosted_note_names_the_server_to_open_it_on() =>
        Assert.Contains("Open the session on IT-PC094 and answer it",
            ResumeLanding.Note(ScreenWait.Picker, LandingRoad.Handover, Maybe.From("IT-PC094")));

    [Fact]
    public void The_resume_note_is_unchanged_by_the_road_overload() =>
        Assert.Equal(ResumeLanding.Note(ScreenWait.Unknown), ResumeLanding.Note(ScreenWait.Unknown, LandingRoad.Resume, Maybe<string>.None));

    [Theory]
    [InlineData(ScreenWait.OtherAccount)]
    [InlineData(ScreenWait.Picker)]
    [InlineData(ScreenWait.Unknown)]
    public void A_screen_wait_survives_the_screen_acts_road(ScreenWait wait) =>
        Assert.Equal(wait, ResumeLanding.FromRoad(ResumeLanding.RoadOf(wait)));

    [Fact]
    public void A_road_this_build_does_not_know_reads_as_unknown() =>
        Assert.Equal(ScreenWait.Unknown, ResumeLanding.FromRoad("some-newer-wait"));

    [Fact]
    public void A_hosted_session_is_stuck_only_running_idle_and_past_its_start() =>
        Assert.Equal((true, false, false, false),
            (ResumeLanding.HostedStuck(running: true, busy: false, waitsAtStart: false),
             ResumeLanding.HostedStuck(running: true, busy: true, waitsAtStart: false),
             ResumeLanding.HostedStuck(running: true, busy: false, waitsAtStart: true),
             ResumeLanding.HostedStuck(running: false, busy: false, waitsAtStart: false)));
}
