using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// Task c4e6d782: Claude Code's red lines sorted into what Deskbar does about them (TurnErrorKinds' header). The entries
// below are the shapes measured in Petre's transcripts on 2026-12-15, trimmed to the fields the parser reads.
public class TurnErrorKindsTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 6, 0, 0, TimeSpan.Zero);

    static string Entry(string error, string? apiError, string text, string extra = "") =>
        "{\"type\":\"assistant\",\"uuid\":\"u1\",\"timestamp\":\"2026-12-15T05:58:00Z\",\"isApiErrorMessage\":true,"
        + $"\"error\":\"{error}\"," + (apiError is null ? "" : $"\"apiError\":\"{apiError}\",") + extra
        + "\"message\":{\"model\":\"<synthetic>\",\"stop_reason\":\"stop_sequence\",\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}}";

    static TurnError Parsed(string line) => ClaudeTranscript.LastTurnError([line]).Value;

    [Fact]
    public void Thrashing_is_a_full_context_with_its_codes_and_text()
    {
        var error = Parsed(Entry("invalid_request", "autocompact_thrashing", "Autocompact is thrashing: the context refilled"));
        Assert.Equal(TurnErrorKind.ContextFull, error.Kind);
        Assert.Equal("invalid_request", error.Code);
        Assert.Equal("autocompact_thrashing", error.ApiError);
        Assert.Equal("Autocompact is thrashing: the context refilled", error.Text);
    }

    [Fact]
    public void Prompt_too_long_is_a_full_context_by_its_text()
    {
        Assert.Equal(TurnErrorKind.ContextFull, Parsed(Entry("invalid_request", null, "Prompt is too long")).Kind);
        // Any other invalid request is not something a fresh session fixes.
        Assert.Equal(TurnErrorKind.Other, Parsed(Entry("invalid_request", null, "Something else")).Kind);
    }

    [Fact]
    public void Server_and_connection_errors_are_transient()
    {
        Assert.Equal(TurnErrorKind.Transient, Parsed(Entry("server_error", null, "API Error: Server error mid-response.")).Kind);
        Assert.Equal(TurnErrorKind.Transient, Parsed(Entry("server_error", "connection_failed", "API Error: Can't reach the API server")).Kind);
    }

    [Fact]
    public void A_reset_makes_a_limit_and_the_login_stays_a_login()
    {
        var fable = Parsed(Entry("rate_limit", "model_requires_usage_credits", "You've reached your Fable limit.",
            "\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":1794448800}},"));
        Assert.Equal(TurnErrorKind.Limit, fable.Kind);
        Assert.Equal(TurnErrorKind.Login, Parsed(Entry("authentication_failed", null, "Please run /login")).Kind);
    }

    [Fact]
    public void Unknown_codes_are_put_to_the_user()
    {
        Assert.Equal(TurnErrorKind.Other, Parsed(Entry("oauth_org_not_allowed", null, "Your organization has disabled Claude subscription access")).Kind);
        Assert.Equal(TurnErrorKind.Other, Parsed(Entry("something_new", "brand_new", "New thing")).Kind);
    }

    static TurnError Transient(DateTimeOffset at) => new(Maybe<DateTimeOffset>.None) { At = at, Code = "server_error" };

    [Fact]
    public void A_transient_error_waits_a_minute_then_retries_three_times_then_asks()
    {
        Assert.Equal(TurnErrorStep.Wait, TurnErrorKinds.StepFor(Transient(Now.AddSeconds(-20)), 0, background: true, Now));
        Assert.Equal(TurnErrorStep.Retry, TurnErrorKinds.StepFor(Transient(Now.AddMinutes(-2)), 0, background: true, Now));
        Assert.Equal(TurnErrorStep.Retry, TurnErrorKinds.StepFor(Transient(Now.AddMinutes(-2)), 2, background: true, Now));
        Assert.Equal(TurnErrorStep.Ask, TurnErrorKinds.StepFor(Transient(Now.AddMinutes(-2)), 3, background: true, Now));
    }

    [Fact]
    public void A_window_session_is_asked_about_what_Deskbar_cannot_do_from_outside()
    {
        var full = new TurnError(Maybe<DateTimeOffset>.None) { At = Now.AddMinutes(-2), ApiError = "autocompact_thrashing" };
        Assert.Equal(TurnErrorStep.Clear, TurnErrorKinds.StepFor(full, 0, background: true, Now));
        // A fresh one waits: the list still holds the session working for a poll or two, and Clear refuses that.
        Assert.Equal(TurnErrorStep.Wait, TurnErrorKinds.StepFor(full with { At = Now.AddSeconds(-10) }, 0, background: true, Now));
        Assert.Equal(TurnErrorStep.Ask, TurnErrorKinds.StepFor(full, 0, background: false, Now));
        Assert.Equal(TurnErrorStep.Ask, TurnErrorKinds.StepFor(Transient(Now.AddMinutes(-2)), 0, background: false, Now));
    }

    [Fact]
    public void Limits_and_logins_are_left_to_the_keeper()
    {
        var limit = new TurnError(Now.AddHours(1)) { At = Now };
        Assert.Equal(TurnErrorStep.None, TurnErrorKinds.StepFor(limit, 0, background: true, Now));
        Assert.False(TurnErrorKinds.ActedOnHere(limit));
        Assert.False(TurnErrorKinds.ActedOnHere(Transient(Now)));
        Assert.True(TurnErrorKinds.ActedOnHere(new TurnError(Maybe<DateTimeOffset>.None) { Code = "oauth_org_not_allowed" }));
    }

    [Fact]
    public void The_question_quotes_Claudes_line()
    {
        var error = new TurnError(Maybe<DateTimeOffset>.None) { Code = "oauth_org_not_allowed", Text = "Your organization has disabled it" };
        Assert.Contains("> Your organization has disabled it", TurnErrorKinds.Question(error, 0, background: true));
        Assert.Contains("> server_error", TurnErrorKinds.Question(Transient(Now), 3, background: true));
    }
}
