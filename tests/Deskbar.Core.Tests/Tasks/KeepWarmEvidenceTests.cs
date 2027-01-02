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

    // Deskbar-reports #209: a ping resumed a session whose turn and subagents had been interrupted, and the resume started the
    // subagents again. The lines below are shaped as Claude Code 2.1.353 to 2.1.358 writes them.
    static string TurnDuration(DateTimeOffset at, int agents = 0, int workflows = 0) =>
        "{\"type\":\"system\",\"subtype\":\"turn_duration\",\"timestamp\":\"" + Stamp(at) + "\",\"durationMs\":1000"
        + (agents > 0 ? ",\"pendingBackgroundAgentCount\":" + agents : "") + (workflows > 0 ? ",\"pendingWorkflowCount\":" + workflows : "") + "}";

    static string ToolResult(DateTimeOffset at, string result) =>
        "{\"type\":\"user\",\"uuid\":\"t" + at.Ticks + "\",\"timestamp\":\"" + Stamp(at) + "\",\"toolUseResult\":" + result
        + ",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"x\",\"content\":\"ok\"}]}}";

    static string Launch(DateTimeOffset at, string agent) => ToolResult(at, "{\"status\":\"async_launched\",\"agentId\":\"" + agent + "\"}");

    static string Report(DateTimeOffset at, string status, params string[] ids) =>
        "{\"type\":\"queue-operation\",\"operation\":\"enqueue\",\"timestamp\":\"" + Stamp(at) + "\",\"content\":"
        + System.Text.Json.JsonSerializer.Serialize("<task-notification>\n" + string.Concat(ids.Select(id => $"<task-id>{id}</task-id>\n")) + $"<status>{status}</status>\n</task-notification>") + "}";

    static Result<KeepWarmPlan> Judged(IReadOnlyList<string> tail, IReadOnlyCollection<string> stops) =>
        KeepWarm.JudgeTail(new KeepWarmCandidate(Guid.NewGuid(), "t", new TaskSession("s1", @"E:\x", T, Maybe<DateTimeOffset>.None), T, true),
            tail, stops, Maybe<long>.None, 0, false, T.AddMinutes(30));

    [Theory]
    [InlineData("[Request interrupted by user]")]
    [InlineData("[Request interrupted by user for tool use]")]
    public void An_interrupted_session_gets_no_round_until_its_next_turn(string marker)
    {
        string[] interrupted = [Prompt(T), Reply(T.AddMinutes(1), stop: "tool_use"), Prompt(T.AddMinutes(2), marker)];

        Assert.Contains("interrupted", Judged(interrupted, NoStops).Error);
        // A round made before does not hide it, and a real turn ends it.
        Assert.Contains("interrupted", Judged([.. interrupted, Prompt(T.AddMinutes(3), Round), Reply(T.AddMinutes(3), "OK")], NoStops).Error);
        Assert.True(Judged([.. interrupted, Prompt(T.AddMinutes(3)), Reply(T.AddMinutes(4))], NoStops).IsSuccess);
    }

    // Hold and the reserve stop can leave the same marker, and a held task is kept warm on purpose.
    [Fact]
    public void A_turn_Deskbar_stopped_is_kept_warm_unless_it_left_subagents()
    {
        var marker = Prompt(T.AddMinutes(3), "[Request interrupted by user]");
        var id = ClaudeTranscript.LastTurnId([marker]).Value;

        Assert.True(Judged([Prompt(T), Reply(T.AddMinutes(1)), marker], [id]).IsSuccess);
        Assert.Contains("subagents", Judged([Prompt(T), Reply(T.AddMinutes(1)), Launch(T.AddMinutes(2), "a1"), marker], [id]).Error);
    }

    // Deskbar-reports #212: a resume of a session whose last entry has no reply first writes this entry, then the message it
    // was resumed with. Cut from a held session's transcript of 2026-12-15 (CLI 2.1.348) to the fields read.
    static string ResumeFiller(DateTimeOffset at, string stop = "stop_sequence") =>
        "{\"type\":\"assistant\",\"isSidechain\":false,\"uuid\":\"f" + at.Ticks + "\",\"timestamp\":\"" + Stamp(at)
        + "\",\"message\":{\"model\":\"<synthetic>\",\"role\":\"assistant\",\"stop_reason\":\"" + stop + "\",\"stop_sequence\":\"\",\"content\":"
        + "[{\"type\":\"text\",\"text\":\"No response requested.\"}]},\"isApiErrorMessage\":false}";

    // The held session's own sequence: the stop's marker, the ping's resume (filler, ping, OK), then the next scan.
    [Theory]
    [InlineData("[Request interrupted by user for tool use]")]
    [InlineData("a prompt `claude stop` ended before its reply")]
    public void A_held_session_is_warmed_again_after_its_first_round(string last)
    {
        string[] stopped = [Prompt(T), Reply(T.AddMinutes(1)), Prompt(T.AddMinutes(2), last)];
        string[] warmed = [.. stopped, ResumeFiller(T.AddMinutes(20)), Prompt(T.AddMinutes(20), Round), Reply(T.AddMinutes(20), "OK")];
        var id = ClaudeTranscript.LastTurnId(stopped).Value;

        Assert.Equal(id, ClaudeTranscript.LastTurnId(warmed).Value);
        Assert.True(Judged(warmed, [id]).IsSuccess);
        // One the user stopped or a crash cut off still gets no round.
        Assert.True(Judged(warmed, NoStops).IsFailure);
    }

    // The filler answers nothing, so what stood before it decides. The same words with end_turn close a turn that ran.
    [Fact]
    public void A_resumes_filler_is_no_turn_of_its_own()
    {
        Assert.True(ClaudeTranscript.WasCutOff([Prompt(T), ResumeFiller(T.AddMinutes(1))]));
        Assert.False(ClaudeTranscript.WasCutOff([Prompt(T), Prompt(T, "[Request interrupted by user]"), ResumeFiller(T.AddMinutes(1))]));
        Assert.True(ClaudeTranscript.LastTurnError([Prompt(T), LimitError(T.AddMinutes(1)), ResumeFiller(T.AddMinutes(2))]).HasValue);
        Assert.False(ClaudeTranscript.WasCutOff([Prompt(T), ResumeFiller(T.AddMinutes(1), stop: "end_turn")]));
    }

    [Fact]
    public void A_session_whose_turn_ended_with_subagents_out_gets_no_round_until_a_turn_ends_with_none()
    {
        string[] left = [Prompt(T), Launch(T, "a1"), Reply(T.AddMinutes(1)), TurnDuration(T.AddMinutes(1), agents: 1)];

        Assert.Contains("subagents", Judged(left, NoStops).Error);
        Assert.Contains("subagents", Judged([Prompt(T), Reply(T.AddMinutes(1)), TurnDuration(T.AddMinutes(1), workflows: 1)], NoStops).Error);
        Assert.True(Judged([.. left, Report(T.AddMinutes(5), "completed", "a1"), Prompt(T.AddMinutes(5)), Reply(T.AddMinutes(6)), TurnDuration(T.AddMinutes(6))], NoStops).IsSuccess);
    }

    [Fact]
    public void A_launch_after_the_last_count_is_left_until_its_end_is_reported()
    {
        string[] launched = [TurnDuration(T), Launch(T.AddMinutes(1), "a1"), Launch(T.AddMinutes(1), "a2")];

        Assert.True(ClaudeTranscript.SubagentsLeft(launched));
        Assert.True(ClaudeTranscript.SubagentsLeft([.. launched, Report(T.AddMinutes(2), "killed", "a1")]));
        Assert.True(ClaudeTranscript.SubagentsLeft([.. launched, Report(T.AddMinutes(2), "running", "a1", "a2")]));
        // One report can name several ("2 background agents didn't finish before the previous session ended").
        Assert.False(ClaudeTranscript.SubagentsLeft([.. launched, Report(T.AddMinutes(2), "failed", "a1", "a2")]));
        // A finished subagent a message started again.
        Assert.True(ClaudeTranscript.SubagentsLeft([TurnDuration(T), ToolResult(T.AddMinutes(1), "{\"resumedAgentId\":\"a3\"}")]));
    }

    // Without a count the lines may miss an earlier launch, so the caller reads further back.
    [Fact]
    public void Only_a_turns_own_end_line_is_a_count()
    {
        Assert.True(ClaudeTranscript.HasSubagentCount([Prompt(T), TurnDuration(T)]));
        Assert.False(ClaudeTranscript.HasSubagentCount([Prompt(T, "the \"turn_duration\" line"), Launch(T, "a1")]));
    }

    [Fact]
    public void A_background_command_is_no_subagent() =>
        Assert.False(ClaudeTranscript.SubagentsLeft([TurnDuration(T), ToolResult(T.AddMinutes(1), "{\"backgroundTaskId\":\"b1\"}")]));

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

    // Deskbar task d58aa7c7: the office network reset every connection for 17 minutes, and Claude Code went on retrying a
    // round until the cache was gone. What its transcript holds meanwhile: the round's prompt, then only request lines.
    static string Request(DateTimeOffset at) => "{\"type\":\"api-request\",\"timestamp\":\"" + Stamp(at) + "\",\"params\":{\"model\":\"claude-opus-5-5\"}}";

    [Fact]
    public void A_round_still_retrying_is_unanswered_until_its_cache_expires()
    {
        string[] retrying = [Prompt(T), Reply(T), Prompt(T.AddMinutes(50), Round), Request(T.AddMinutes(50)), Request(T.AddMinutes(51))];

        Assert.Equal(T.AddHours(1), KeepWarm.UnansweredUntil(retrying).Value);
    }

    [Fact]
    public void A_round_with_an_answer_an_error_or_another_prompt_after_it_is_not_unanswered()
    {
        string[] round = [Prompt(T), Reply(T), Prompt(T.AddMinutes(50), Round), Request(T.AddMinutes(50))];

        Assert.True(KeepWarm.UnansweredUntil([.. round, Reply(T.AddMinutes(59), "OK")]).HasNoValue);
        Assert.True(KeepWarm.UnansweredUntil([.. round, LimitError(T.AddMinutes(59))]).HasNoValue);
        Assert.True(KeepWarm.UnansweredUntil([.. round, Prompt(T.AddMinutes(59), "next")]).HasNoValue);
        // Typed into the session while the round retries: only queued so far.
        Assert.True(KeepWarm.UnansweredUntil([.. round, "{\"type\":\"queue-operation\",\"operation\":\"enqueue\",\"content\":\"my answer\"}"]).HasNoValue);
        // No round at the end, or no call to date the cache by: nothing to stop.
        Assert.True(KeepWarm.UnansweredUntil([Prompt(T), Reply(T), Prompt(T.AddMinutes(50), "next")]).HasNoValue);
        Assert.True(KeepWarm.UnansweredUntil([Prompt(T.AddMinutes(50), Round), Request(T.AddMinutes(50))]).HasNoValue);
    }

    // The keeper must not resume it to carry on: that would pay for the very reload the stop saved.
    [Fact]
    public void A_session_stopped_in_an_unanswered_round_does_not_read_as_cut_off() =>
        Assert.False(ClaudeTranscript.WasCutOff([Prompt(T), Reply(T), Prompt(T.AddMinutes(50), Round), Request(T.AddMinutes(50))]));
}
