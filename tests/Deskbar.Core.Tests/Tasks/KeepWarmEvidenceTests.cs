using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The review's blocker on keep-warm (task c7626c04): a round's prompt and "OK" must never erase what Deskbar's held work
// reads from the end of a transcript. A session whose tail holds such evidence gets no round (KeepWarm.Blocked), and the
// readers skip rounds anyway (KeepWarm.WithoutRounds).
public class KeepWarmEvidenceTests
{
    static readonly DateTimeOffset T = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset ResetsAt = new(2026, 11, 29, 14, 10, 0, TimeSpan.Zero);
    static readonly string Round = SessionBriefing.KeepWarm(Guid.Parse("12345678-0000-0000-0000-000000000000"));

    static string Stamp(DateTimeOffset at) => at.ToString("O");

    static string Prompt(DateTimeOffset at, string text = "go") =>
        "{\"type\":\"user\",\"uuid\":\"u" + at.Ticks + "\",\"timestamp\":\"" + Stamp(at) + "\",\"message\":{\"role\":\"user\",\"content\":"
        + System.Text.Json.JsonSerializer.Serialize(text) + "}}";

    static string Reply(DateTimeOffset at, string text = "ok", string stop = "end_turn") =>
        "{\"type\":\"assistant\",\"timestamp\":\"" + Stamp(at) + "\",\"requestId\":\"r" + at.Ticks + "\",\"message\":{\"id\":\"m" + at.Ticks
        + "\",\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"stop_reason\":\"" + stop + "\",\"content\":[{\"type\":\"text\",\"text\":\"" + text
        + "\"}],\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":500,\"cache_read_input_tokens\":299000,\"output_tokens\":5,"
        + "\"cache_creation\":{\"ephemeral_1h_input_tokens\":500,\"ephemeral_5m_input_tokens\":0}}}}";

    static string LimitError(DateTimeOffset at) =>
        "{\"type\":\"assistant\",\"timestamp\":\"" + Stamp(at) + "\",\"isApiErrorMessage\":true,\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
        + ResetsAt.ToUnixTimeSeconds() + "}},\"message\":{\"model\":\"<synthetic>\",\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\"}}";

    static readonly IReadOnlyCollection<string> NoStops = [];

    [Fact]
    public void A_finished_turn_is_not_blocked() =>
        Assert.True(KeepWarm.Blocked([Prompt(T), Reply(T.AddMinutes(1))], NoStops, T.AddMinutes(20)).HasNoValue);

    [Fact]
    public void A_cut_off_turn_blocks_a_round_and_a_round_does_not_hide_it()
    {
        string[] cut = [Prompt(T), Reply(T.AddMinutes(1), stop: "tool_use")];

        Assert.Contains("cut off", KeepWarm.Blocked(cut, NoStops, T.AddMinutes(20)).Value);
        Assert.True(ClaudeTranscript.WasCutOff([.. cut, Prompt(T.AddMinutes(50), Round), Reply(T.AddMinutes(50), "OK")], NoStops));
    }

    [Fact]
    public void An_api_error_blocks_a_round_and_a_round_does_not_hide_it()
    {
        string[] stopped = [Prompt(T), LimitError(T.AddMinutes(1))];

        Assert.Contains("API error", KeepWarm.Blocked(stopped, NoStops, T.AddMinutes(20)).Value);
        Assert.True(ClaudeTranscript.LastTurnError([.. stopped, Prompt(T.AddMinutes(50), Round), Reply(T.AddMinutes(50), "OK")]).HasValue);
    }

    // A session that holds itself on a limit that is gone: its last words say "limit", which a round's "OK" would replace.
    [Fact]
    public void A_session_holding_itself_on_the_limit_is_blocked_and_a_round_does_not_hide_its_words()
    {
        string[] held = [Prompt(T), LimitError(T.AddMinutes(1)), Prompt(T.AddMinutes(10), "status?"), Reply(T.AddMinutes(11), "It is waiting for the usage limit to lift at 14:10.")];

        Assert.Contains("holds itself", KeepWarm.Blocked(held, NoStops, T.AddMinutes(30)).Value);
        Assert.True(UsageLimitSigns.HeldAfterLift([.. held, Prompt(T.AddMinutes(60), Round), Reply(T.AddMinutes(60), "OK")]).HasValue);
    }

    [Fact]
    public void Without_rounds_drops_only_the_round_and_its_reply()
    {
        string[] lines = [Prompt(T), Reply(T.AddMinutes(1)), Prompt(T.AddMinutes(50), Round), Reply(T.AddMinutes(50), "OK"), Prompt(T.AddMinutes(70), "next")];

        Assert.Equal([lines[0], lines[1], lines[4]], KeepWarm.WithoutRounds(lines));
        Assert.Equal(lines[..2], KeepWarm.WithoutRounds(lines[..2]));
    }

    [Fact]
    public void Judge_from_the_tail_reads_its_last_call_and_refuses_a_blocked_one()
    {
        var candidate = new KeepWarmCandidate(Guid.NewGuid(), "t", new TaskSession("s1", @"E:\x", T, Maybe<DateTimeOffset>.None), T, true);
        var now = T.AddMinutes(30);

        var plan = KeepWarm.JudgeTail(candidate, [Prompt(T), Reply(T.AddMinutes(1))], NoStops, Maybe<long>.None, 0, false, now);
        var blocked = KeepWarm.JudgeTail(candidate, [Prompt(T), Reply(T.AddMinutes(1), stop: "tool_use")], NoStops, Maybe<long>.None, 0, false, now);

        Assert.Equal(T.AddMinutes(51), plan.Value.NextAt);
        Assert.Contains("cut off", blocked.Error);
    }
}
