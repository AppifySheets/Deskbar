using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Task f106a9d2: a dead Claude login is seen in a transcript and in the usage probe's output, holds its sessions until the
// probe answers again, and the keeper then wakes them (ClaudeLogin, SessionKeeper.MayWake).
public class ClaudeLoginTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 7, 6, 12, 0, TimeSpan.Zero);

    // Session 21ebb7b6's last entry on 2026-12-07 (Claude Code 2.1.337), cut to the fields that matter.
    const string LoginExpired =
        """{"parentUuid":"7d3c9344","isSidechain":false,"type":"assistant","uuid":"3f0ff3e9","timestamp":"2026-12-07T06:07:58.187Z","message":{"model":"<synthetic>","role":"assistant","stop_reason":"stop_sequence","type":"message","content":[{"type":"text","text":"Login expired · Please run /login"}]},"error":"authentication_failed","isApiErrorMessage":true,"sessionId":"21ebb7b6"}""";

    const string Prompt = """{"type":"user","uuid":"u1","timestamp":"2026-12-07T06:07:50.000Z","message":{"role":"user","content":"carry on"}}""";

    const string ServerError =
        """{"type":"assistant","uuid":"e1","timestamp":"2026-12-07T06:07:58.187Z","message":{"model":"<synthetic>","stop_reason":"stop_sequence","content":[{"type":"text","text":"API Error: 529 overloaded"}]},"isApiErrorMessage":true}""";

    // The usage probe's answer while the login was dead (the trace at 06:07:58Z), the assistant line and the start of the
    // result line.
    const string ProbeLoginFailed =
        """
        {"type":"assistant","message":{"model":"<synthetic>","content":[{"type":"text","text":"Failed to authenticate: OAuth session expired and could not be refreshed"}]},"session_id":"272a321c","timestamp":"2026-12-07T06:07:58.028Z","error":"authentication_failed","is_api_error_message":true}
        {"type":"result","subtype":"success","is_error":true,"terminal_reason":"api_error","session_id":"272a321c"}
        """;

    static readonly DateTimeOffset ErrorAt = new(2026, 12, 7, 6, 7, 58, 187, TimeSpan.Zero);

    [Fact]
    public void A_turn_that_ended_on_the_login_notice_is_a_login_error_with_no_reset()
    {
        var error = ClaudeTranscript.LastTurnError([Prompt, LoginExpired]);

        Assert.True(error.Value.Login);
        Assert.False(error.Value.ResetsAt.HasValue);
        Assert.Equal(ErrorAt, error.Value.At.Value);
        // Still cut off, so the resume tells it to continue.
        Assert.True(ClaudeTranscript.WasCutOff([Prompt, LoginExpired]));
    }

    [Fact]
    public void Another_api_error_is_no_login_error() =>
        Assert.False(ClaudeTranscript.LastTurnError([Prompt, ServerError]).Value.Login);

    [Fact]
    public void The_probe_output_shows_a_dead_login()
    {
        Assert.True(ClaudeLogin.ExpiredIn(ProbeLoginFailed));
        Assert.False(ClaudeLogin.ExpiredIn("""{"type":"result","subtype":"success","result":"OK"}"""));
        Assert.False(ClaudeLogin.ExpiredIn("claude was not found"));
    }

    [Fact]
    public void The_login_is_dead_from_a_failed_probe_until_a_later_good_one()
    {
        Assert.False(ClaudeLogin.Dead(Maybe<DateTimeOffset>.None, Maybe<DateTimeOffset>.None));
        Assert.True(ClaudeLogin.Dead(Now.AddMinutes(-3), Maybe<DateTimeOffset>.None));
        Assert.True(ClaudeLogin.Dead(Now.AddMinutes(-3), Now.AddHours(-8)));
        Assert.False(ClaudeLogin.Dead(Now.AddMinutes(-3), Now.AddMinutes(-2)));
    }

    [Fact]
    public void A_login_error_holds_until_the_probe_answers_after_it()
    {
        var error = new TurnError(Maybe<DateTimeOffset>.None) { At = ErrorAt, Login = true };

        Assert.True(ClaudeLogin.Holds(error, Maybe<DateTimeOffset>.None));
        Assert.True(ClaudeLogin.Holds(error, ErrorAt.AddMinutes(-1)));
        Assert.False(ClaudeLogin.Holds(error, ErrorAt.AddMinutes(2)));
        // A usage limit's error is not the login's to hold.
        Assert.False(ClaudeLogin.Holds(error with { Login = false }, Maybe<DateTimeOffset>.None));
    }

    [Fact]
    public void The_bar_line_says_what_to_do_in_red_and_how_many_wait()
    {
        var line = ClaudeLogin.ExpiredLine(Now.AddHours(-8), 23, TimeZoneInfo.Utc);

        Assert.Equal("Claude login expired · click to sign in", line.Left);
        Assert.True(line.SignIn);
        Assert.Equal("", line.Right);
        Assert.Equal(UsageLevel.Near, line.Level);
        Assert.Contains("since 22:12", line.Tip);
        Assert.Contains("23 tasks stopped on it", line.Tip);
        Assert.DoesNotContain("stopped on it", ClaudeLogin.ExpiredLine(Now, 0, TimeZoneInfo.Utc).Tip);
    }

    // --- the keeper ------------------------------------------------------------------------------------------------------

    static readonly TurnError Login = new(Maybe<DateTimeOffset>.None) { At = ErrorAt, Login = true };

    static TaskSession Session(string id) => new(id, @"E:\repos\X", Now.AddHours(-10), Maybe<DateTimeOffset>.None);

    static TaskItem Task(params TaskSession[] sessions) =>
        new(Guid.NewGuid(), "t", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, Now.AddDays(-1),
            Now.AddMinutes(-5), Now.AddDays(-1), sessions, Array.Empty<TaskComment>());

    static ClaudeAgent Background(string sessionId) => new(sessionId, sessionId[..2], @"E:\repos\X", true, false, "");

    static IReadOnlyList<KeeperStep> Plan(TaskItem task, IReadOnlyCollection<ClaudeAgent> live,
        Maybe<DateTimeOffset> loginBack, Maybe<DateTimeOffset> limitLifted = default) =>
        SessionKeeper.Plan(new TaskBoard([task]), live, ResumeLedger.Empty, _ => true, _ => true, Now,
            limitedUntil: _ => Login, limitLifted: limitLifted, loginBack: loginBack);

    // The night of 2026-12-06: every wake went into the dead login. Now nothing is woken while it is dead.
    [Fact]
    public void While_the_login_is_dead_a_login_stop_is_not_woken()
    {
        var task = Task(Session("s1"));
        Assert.Empty(Plan(task, [Background("s1")], Maybe<DateTimeOffset>.None));
        Assert.Empty(Plan(task, [], Maybe<DateTimeOffset>.None));
        Assert.Empty(Plan(task, [], ErrorAt.AddMinutes(-1)));
    }

    // A usage limit's proof says the API answers, not that this machine's login works: it wakes no login stop.
    [Fact]
    public void A_usage_limit_proof_does_not_wake_a_login_stop() =>
        Assert.Empty(Plan(Task(Session("s1")), [Background("s1")], Maybe<DateTimeOffset>.None, ErrorAt.AddMinutes(3)));

    // Petre logged in at 06:10Z and the probe answered at 06:10:14Z: the idle background session is restarted.
    [Fact]
    public void Once_the_probe_answers_a_listed_idle_session_is_restarted_and_told_the_login_works()
    {
        var resume = Assert.IsType<KeeperStep.Resume>(Assert.Single(Plan(Task(Session("s1")), [Background("s1")], ErrorAt.AddMinutes(2))));

        Assert.Equal("s1", resume.StopFirst.Value);
        Assert.True(resume.AfterLimit);
        Assert.True(resume.AfterLogin);
        Assert.True(resume.SendContinue);
    }

    [Fact]
    public void Once_the_probe_answers_a_session_not_listed_is_resumed() =>
        Assert.True(Assert.IsType<KeeperStep.Resume>(Assert.Single(Plan(Task(Session("s1")), [], ErrorAt.AddMinutes(2)))).AfterLogin);

    // A wake that has not written to the transcript yet is not repeated (MayWake's "woken since the error").
    [Fact]
    public void A_session_woken_since_its_error_is_not_woken_again()
    {
        var task = Task(Session("s1"));
        var ledger = ResumeLedger.Empty.Record("s1", ErrorAt.AddMinutes(2));
        Assert.Empty(SessionKeeper.Plan(new TaskBoard([task]), [], ledger, _ => true, _ => true, Now,
            limitedUntil: _ => Login, loginBack: ErrorAt.AddMinutes(3)));
    }

    [Fact]
    public void The_resume_message_says_the_login_works_again()
    {
        var id = Guid.NewGuid();
        var message = SessionKeeper.Continue(id, afterLimit: true, afterLogin: true);

        Assert.StartsWith(SessionKeeper.ResumeOpening, message);
        Assert.Contains("login works again", message);
        Assert.EndsWith(SessionKeeper.TaskLine(id), message);
        Assert.Equal(SessionKeeper.LimitContinueMessage + "\n" + SessionKeeper.TaskLine(id), SessionKeeper.Continue(id, afterLimit: true));
    }
}
