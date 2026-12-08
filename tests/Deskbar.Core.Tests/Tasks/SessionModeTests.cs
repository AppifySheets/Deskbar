using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task 423db406: a session's permission mode on its task's page. The modes' names and the terminal's footer
// (SessionModes), the Shift+Tab loop that switches a running session (ModeSwitch) against a fake attached terminal, and
// where the mode comes from: the hook's permission_mode, the transcript's permission-mode line, TaskService's record.
public sealed class SessionModeTests
{
    static readonly DateTimeOffset clock = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    // ---- the names ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("default", SessionMode.Manual)]
    [InlineData("manual", SessionMode.Manual)]
    [InlineData("acceptEdits", SessionMode.AcceptEdits)]
    [InlineData("plan", SessionMode.Plan)]
    [InlineData("auto", SessionMode.Auto)]
    [InlineData("bypassPermissions", SessionMode.Bypass)]
    [InlineData("dontAsk", SessionMode.DontAsk)]
    public void A_setting_name_is_its_mode(string setting, SessionMode mode) =>
        Assert.Equal(mode, SessionModes.FromSetting(setting).Value);

    [Theory]
    [InlineData("superMode")]
    [InlineData("")]
    [InlineData(null)]
    public void A_setting_this_Deskbar_does_not_know_is_no_mode(string? setting) =>
        Assert.True(SessionModes.FromSetting(setting).HasNoValue);

    [Fact]
    public void The_menu_offers_the_cycles_five_modes_and_never_dont_ask() =>
        Assert.Equal([SessionMode.Manual, SessionMode.AcceptEdits, SessionMode.Plan, SessionMode.Auto, SessionMode.Bypass], SessionModes.Offered);

    // ---- the footer ---------------------------------------------------------------------------------------------------

    // The shape `claude attach` drew on 2026-12-06 (Claude Code 2.1.337): the whole line between cursor moves.
    static string Drawn(string footer) => $"\u001b[27;3H\u001b[?25l  {footer} · ← 27 agents\u001b[K\u001b[27;3H\u001b[?25h";

    [Theory]
    [InlineData("⏸ manual mode on", SessionMode.Manual)]
    [InlineData("⏵⏵ accept edits on (shift+tab to cycle)", SessionMode.AcceptEdits)]
    [InlineData("⏸ plan mode on (shift+tab to cycle)", SessionMode.Plan)]
    [InlineData("⏵⏵ auto mode on (shift+tab to cycle)", SessionMode.Auto)]
    [InlineData("⏵⏵ bypass permissions on (shift+tab to cycle)", SessionMode.Bypass)]
    public void The_footer_in_a_terminals_output_names_the_mode(string footer, SessionMode mode) =>
        Assert.Equal(mode, SessionModes.FooterIn("\u001b]0;title\u0007" + Drawn(footer)).Value);

    [Fact]
    public void The_last_footer_counts_and_no_footer_is_none()
    {
        Assert.Equal(SessionMode.Plan, SessionModes.FooterIn(Drawn("⏵⏵ auto mode on") + Drawn("⏸ manual mode on") + Drawn("⏸ plan mode on")).Value);
        Assert.True(SessionModes.FooterIn("\u001b[2J> hello\r\n").HasNoValue);
    }

    // The page's pill (task afeee4ef): the footer's words without "on", then what a switch under way says. Why a mode cannot be
    // switched is the pill's tooltip, not part of its words.
    [Theory]
    [InlineData(SessionMode.Manual, "Manual mode")]
    [InlineData(SessionMode.AcceptEdits, "Accept edits")]
    [InlineData(SessionMode.Plan, "Plan mode")]
    [InlineData(SessionMode.Auto, "Auto mode")]
    [InlineData(SessionMode.Bypass, "Bypass permissions")]
    [InlineData(SessionMode.DontAsk, "Don't ask mode")]
    public void A_modes_label_is_the_terminals_footer_words_without_on(SessionMode mode, string label) =>
        Assert.Equal(label, SessionModes.Label(mode));

    [Fact]
    public void The_pill_says_the_mode_or_where_a_switch_under_way_is_heading()
    {
        Assert.Equal("Auto mode", SessionModes.Pill(new SessionModeView(SessionMode.Auto, Maybe<string>.None, Maybe<SessionMode>.None)));
        Assert.Equal("Manual mode", SessionModes.Pill(new SessionModeView(SessionMode.Manual, "in VS Code: press Shift+Tab there", Maybe<SessionMode>.None)));
        Assert.Equal("Switching to plan…", SessionModes.Pill(new SessionModeView(SessionMode.Auto, Maybe<string>.None, SessionMode.Plan)));
        Assert.Equal("Switching to bypass permissions…", SessionModes.Pill(new SessionModeView(SessionMode.Auto, Maybe<string>.None, SessionMode.Bypass)));
        Assert.False(new SessionModeView(SessionMode.Auto, "why", Maybe<SessionMode>.None).Switchable);
        Assert.False(new SessionModeView(SessionMode.Auto, Maybe<string>.None, SessionMode.Plan).Switchable);
        Assert.True(new SessionModeView(SessionMode.Auto, Maybe<string>.None, Maybe<SessionMode>.None).Switchable);
    }

    // The mark and the terminal's glyph share one rule: Claude stops in manual and plan, and goes ahead in the others.
    [Fact]
    public void Manual_and_plan_stop_and_the_other_modes_go_ahead()
    {
        Assert.All(new[] { SessionMode.Manual, SessionMode.Plan }, mode => Assert.True(SessionModes.Stops(mode)));
        Assert.All(new[] { SessionMode.AcceptEdits, SessionMode.Auto, SessionMode.Bypass, SessionMode.DontAsk }, mode => Assert.False(SessionModes.Stops(mode)));
        Assert.Equal("⏸", SessionModes.Glyph(SessionMode.Plan));
        Assert.Equal("⏵⏵", SessionModes.Glyph(SessionMode.Auto));
    }

    // ---- the Shift+Tab loop ---------------------------------------------------------------------------------------------

    // A session as `claude attach` shows it: its footer at the start, and the next mode of its cycle at each Shift+Tab. The
    // first `ignore` presses are lost (a session not yet taking input), and a turn in flight redraws the old footer before
    // the new one (`staleRedraw`).
    sealed class FakeSession(SessionMode start, IReadOnlyList<SessionMode> cycle, int ignore = 0, bool staleRedraw = false, bool silent = false,
        int late = 0) : IAttachedTerminal
    {
        SessionMode mode = start;
        int ignored;
        bool held;
        public string Output { get; private set; } = silent ? "\u001b[2J" : "\u001b[2J> the chat\r\n" + Drawn(SessionModes.Glyph(start) + " " + SessionModes.Footer(start));
        public int Presses { get; private set; }
        public bool Disposed { get; private set; }

        public void Send(string keys)
        {
            Assert.Equal(ModeSwitch.ShiftTab, keys);
            Presses++;
            if (ignored++ < ignore) return;
            // A slow press: nothing shows now, and it lands together with the next one.
            if (Presses == late)
            {
                held = true;
                return;
            }
            if (held)
            {
                held = false;
                mode = cycle[(cycle.ToList().IndexOf(mode) + 1) % cycle.Count];
                Output += Drawn(SessionModes.Glyph(mode) + " " + SessionModes.Footer(mode));
            }
            if (staleRedraw) Output += Drawn(SessionModes.Glyph(mode) + " " + SessionModes.Footer(mode));
            mode = cycle[(cycle.ToList().IndexOf(mode) + 1) % cycle.Count];
            Output += Drawn(SessionModes.Glyph(mode) + " " + SessionModes.Footer(mode));
        }

        public void Dispose() => Disposed = true;
    }

    // Measured on 2026-12-06: with --allow-dangerously-skip-permissions, and without it.
    static readonly SessionMode[] WithBypass = [SessionMode.Auto, SessionMode.Manual, SessionMode.AcceptEdits, SessionMode.Plan, SessionMode.Bypass];
    static readonly SessionMode[] WithoutBypass = [SessionMode.Auto, SessionMode.Manual, SessionMode.AcceptEdits, SessionMode.Plan];

    static Task NoWait(TimeSpan _) => Task.CompletedTask;

    [Theory]
    [InlineData(SessionMode.Manual, 1)]
    [InlineData(SessionMode.Plan, 3)]
    [InlineData(SessionMode.Bypass, 4)]
    public async Task Shift_Tab_is_pressed_until_the_footer_shows_the_mode_picked(SessionMode wanted, int presses)
    {
        var session = new FakeSession(SessionMode.Auto, WithBypass);
        Assert.Equal(wanted, (await ModeSwitch.To(session, wanted, NoWait)).Outcome.Value);
        Assert.Equal(presses, session.Presses);
    }

    [Fact]
    public async Task The_mode_in_force_takes_no_press()
    {
        var session = new FakeSession(SessionMode.Plan, WithBypass);
        Assert.Equal(SessionMode.Plan, (await ModeSwitch.To(session, SessionMode.Plan, NoWait)).Outcome.Value);
        Assert.Equal(0, session.Presses);
    }

    // A session started before Deskbar added the flag has no bypass in its cycle: once round, the switch stops and says so.
    [Fact]
    public async Task Bypass_outside_the_cycle_fails_once_round_and_says_why()
    {
        var session = new FakeSession(SessionMode.Manual, WithoutBypass);
        var switched = await ModeSwitch.To(session, SessionMode.Bypass, NoWait);
        Assert.True(switched.Outcome.IsFailure);
        Assert.Contains("not in this session's Shift+Tab cycle", switched.Outcome.Error);
        Assert.Equal(SessionMode.Manual, switched.Last.Value);
        Assert.Equal(WithoutBypass.Length, session.Presses);
    }

    [Fact]
    public async Task A_lost_press_is_pressed_again()
    {
        var session = new FakeSession(SessionMode.Auto, WithBypass, ignore: 1);
        Assert.Equal(SessionMode.Manual, (await ModeSwitch.To(session, SessionMode.Manual, NoWait)).Outcome.Value);
        Assert.Equal(2, session.Presses);
    }

    // A press taken as lost that lands late makes two steps of one (review of the branch): the loop goes on from what the
    // footer shows, round the cycle again, and never takes "back at the start" for "not in the cycle".
    [Fact]
    public async Task A_late_press_that_lands_twice_is_followed_round_to_the_mode_picked()
    {
        var session = new FakeSession(SessionMode.Auto, WithBypass, late: 1);
        var switched = await ModeSwitch.To(session, SessionMode.Manual, NoWait);
        Assert.Equal(SessionMode.Manual, switched.Outcome.Value);
        Assert.Equal(SessionMode.Manual, switched.Last.Value);
        Assert.Equal(6, session.Presses);
    }

    // A question that comes up mid-switch stops the presses at once: Shift+Tab in a permission dialog picks an answer.
    [Fact]
    public async Task A_question_coming_up_stops_the_presses_and_says_where_it_stopped()
    {
        var session = new FakeSession(SessionMode.Auto, WithBypass);
        var switched = await ModeSwitch.To(session, SessionMode.Plan, NoWait, questionUp: () => session.Presses >= 1);
        Assert.True(switched.Outcome.IsFailure);
        Assert.Contains("a question came up", switched.Outcome.Error);
        Assert.Equal(1, session.Presses);
        Assert.Equal(SessionMode.Manual, switched.Last.Value);
    }

    [Fact]
    public void A_dialog_opened_after_the_switch_began_is_seen_and_one_before_is_not()
    {
        var at = clock;
        var service = new TaskService(new MemoryTaskStore(), () => at);
        service.DialogOpened("s1");
        at = clock.AddSeconds(5);
        Assert.False(service.DialogOpenedSince("s1", at));
        service.DialogOpened("s1");
        Assert.True(service.DialogOpenedSince("s1", at));
        Assert.False(service.DialogOpenedSince("s2", clock));
    }

    // A turn in flight redraws the footer it had before the key's: the stale one is not taken for the new mode.
    [Fact]
    public async Task A_redraw_of_the_old_footer_is_not_taken_for_the_new_one()
    {
        var session = new FakeSession(SessionMode.Auto, WithBypass, staleRedraw: true);
        Assert.Equal(SessionMode.AcceptEdits, (await ModeSwitch.To(session, SessionMode.AcceptEdits, NoWait)).Outcome.Value);
        Assert.Equal(2, session.Presses);
    }

    [Fact]
    public async Task A_session_that_never_answers_is_given_up_on()
    {
        var deaf = new FakeSession(SessionMode.Auto, WithBypass, ignore: 100);
        var switched = await ModeSwitch.To(deaf, SessionMode.Plan, NoWait);
        Assert.True(switched.Outcome.IsFailure);
        Assert.Contains("did not answer Shift+Tab", switched.Outcome.Error);
        Assert.Equal(3, deaf.Presses);

        var blank = new FakeSession(SessionMode.Auto, WithBypass, silent: true);
        var none = await ModeSwitch.To(blank, SessionMode.Plan, NoWait);
        Assert.Contains("no mode line", none.Outcome.Error);
        Assert.True(none.Last.HasNoValue);
        Assert.Equal(0, blank.Presses);
    }

    // ---- where the mode comes from --------------------------------------------------------------------------------------

    [Fact]
    public void A_hook_carries_its_permission_mode()
    {
        var hook = ClaudeHookEvent.Parse("""{"hook_event_name":"Stop","session_id":"s1","permission_mode":"plan"}""", "claude-vscode", "1").Value;
        Assert.Equal(SessionMode.Plan, hook.Mode.Value);
        Assert.True(ClaudeHookEvent.Parse("""{"hook_event_name":"Stop","session_id":"s1"}""", "claude-vscode", "1").Value.Mode.HasNoValue);
    }

    // Measured shape: {"type":"permission-mode","permissionMode":"auto","sessionId":...}, written at turn boundaries.
    [Fact]
    public void The_transcripts_last_permission_mode_line_is_its_mode()
    {
        Assert.Equal(SessionMode.AcceptEdits, ClaudeChat.ProgressOf([
            """{"type":"permission-mode","permissionMode":"auto","sessionId":"s1"}""",
            """{"type":"permission-mode","permissionMode":"acceptEdits","sessionId":"s1"}""",
        ]).Mode.Value);
        Assert.True(ClaudeChat.ProgressOf(["""{"type":"permission-mode","permissionMode":"brandNew","sessionId":"s1"}"""]).Mode.HasNoValue);
        // Two polls that differ only in the mode are two progresses, so the page takes the new word in.
        Assert.NotEqual(ChatProgress.None with { Mode = SessionMode.Plan }, ChatProgress.None with { Mode = SessionMode.Auto });
    }

    [Fact]
    public void TaskService_keeps_each_sessions_latest_mode_and_pulses_only_on_a_change()
    {
        var service = new TaskService(new MemoryTaskStore(), () => clock);
        var pulses = new List<string>();
        using var _ = service.ModeChanges.Subscribe(pulses.Add);
        Assert.True(service.ModeOf("s1").HasNoValue);
        service.ModeHeard("s1", SessionMode.Auto);
        service.ModeHeard("s1", SessionMode.Auto);
        service.ModeHeard("s1", SessionMode.Plan);
        Assert.Equal(SessionMode.Plan, service.ModeOf("s1").Value);
        Assert.Equal(["s1", "s1"], pulses);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // ---- the start ------------------------------------------------------------------------------------------------------

    // Bypass is in a task session's cycle only when its start says so; the resumes stay bare (the daemon keeps the start's
    // flags in respawnFlags, measured 2026-12-07; any flag on a resume forks the session).
    [Fact]
    public void A_task_session_starts_with_bypass_in_its_cycle_and_its_resume_stays_bare()
    {
        var task = TaskBoard.Empty.Create("Fix the bar", Maybe<Guid>.None, new TaskSession("s1", @"C:\work", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value.Task;
        Assert.Contains(ClaudeStart.BypassInCycle, ClaudeStart.Arguments(task, "opus"));
        Assert.DoesNotContain(ClaudeStart.BypassInCycle, ManagerSession.ResumeArguments("abc"));
    }
}
