using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Task c14566d4: when the keeper compacts a session before resuming it. The lines are cut down from what Claude Code
// 2.1.332 wrote on 2026-11-29 (an assistant line with usage, and the compact_boundary of probe fe22393e): only the fields
// read are kept.
public class ResumeCompactionTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);

    static string Stamp(DateTimeOffset at) => at.ToString("O");

    // One billed call whose whole prompt is `prompt` tokens, most of it read from the cache, as a long session's calls are.
    // `cache` is the lifetime the call wrote: "1h", "5m", or "" for a call that wrote nothing (all read).
    public static string Call(DateTimeOffset at, long prompt, string model = "claude-opus-5-5", string id = "msg_1", string cache = "1h", long? written = null)
    {
        var w = cache == "" ? 0 : written ?? 1000;
        return "{\"type\":\"assistant\",\"timestamp\":\"" + Stamp(at) + "\",\"requestId\":\"req_" + id + "\",\"message\":{\"id\":\"" + id
            + "\",\"model\":\"" + model + "\",\"role\":\"assistant\",\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":" + w + ","
            + "\"cache_read_input_tokens\":" + (prompt - w - 2) + ",\"output_tokens\":300,"
            + "\"cache_creation\":{\"ephemeral_1h_input_tokens\":" + (cache == "1h" ? w : 0) + ",\"ephemeral_5m_input_tokens\":" + (cache == "5m" ? w : 0) + "}}}}";
    }

    public static string BoundaryLine(DateTimeOffset at, long before, long after) =>
        "{\"type\":\"system\",\"subtype\":\"compact_boundary\",\"timestamp\":\"" + Stamp(at)
        + "\",\"compactMetadata\":{\"trigger\":\"manual\",\"preTokens\":" + before + ",\"durationMs\":22224,\"postTokens\":" + after + "}}";

    const string Prompt = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"go\"}}";

    static bool Wanted(params string[] lines) => ResumeCompaction.VerdictOf(lines, Now) == ResumeCompaction.Verdict.Compact;

    [Fact]
    public void A_big_session_idle_past_the_cache_life_is_compacted() =>
        Assert.True(Wanted(Prompt, Call(Now - TimeSpan.FromHours(2), 300_000), Prompt));

    // The cache lives an hour: inside it the resume reads the conversation at a tenth of the price, so nothing is gained.
    [Fact]
    public void A_session_whose_cache_is_still_warm_is_not() =>
        Assert.False(Wanted(Call(Now - TimeSpan.FromMinutes(50), 300_000)));

    [Fact]
    public void A_small_session_is_not() =>
        Assert.False(Wanted(Call(Now - TimeSpan.FromHours(2), ResumeCompaction.BigPrompt - 1)));

    [Fact]
    public void The_threshold_itself_counts_as_big() =>
        Assert.True(Wanted(Call(Now - TimeSpan.FromHours(2), ResumeCompaction.BigPrompt)));

    // The size that counts is the LAST call's: one made after an earlier compaction is small, and is not compacted again.
    [Fact]
    public void Only_the_last_call_counts() =>
        Assert.False(Wanted(Call(Now - TimeSpan.FromHours(5), 400_000, id: "a"), Call(Now - TimeSpan.FromHours(2), 60_000, id: "b")));

    // A compaction whose resume then made no call (refused by the limit, say) left the old big call last: the boundary
    // after it says the conversation is small now, so the retry does not compact the summary again.
    [Fact]
    public void A_compaction_after_the_last_call_means_it_is_small_now() =>
        Assert.False(Wanted(Call(Now - TimeSpan.FromHours(3), 300_000), BoundaryLine(Now - TimeSpan.FromHours(2), 300_000, 20_000), Prompt));

    // Compacting on Sonnet costs about what a Sonnet or Haiku session's cold resume does, so only dearer models are compacted.
    [Theory]
    [InlineData("claude-opus-5-5", true)]
    [InlineData("claude-fable-5-2", true)]
    [InlineData("claude-sonnet-5-5", false)]
    [InlineData("claude-haiku-5-5", false)]
    public void Only_a_model_dearer_than_the_compaction_is_compacted(string model, bool compacted) =>
        Assert.Equal(compacted, Wanted(Call(Now - TimeSpan.FromHours(2), 300_000, model)));

    [Fact]
    public void A_transcript_with_no_billed_call_is_not() =>
        Assert.False(Wanted(Prompt, "{\"type\":\"assistant\",\"message\":{\"model\":\"<synthetic>\"}}", "not json"));

    // The lifetime is read from what the calls wrote (Petre: what if the 1-hour rule changes?), not assumed.
    [Fact]
    public void A_session_keeping_the_five_minute_cache_is_cold_after_five_minutes() =>
        Assert.True(Wanted(Call(Now - TimeSpan.FromMinutes(10), 300_000, cache: "5m")));

    [Fact]
    public void The_newest_call_that_wrote_decides_the_lifetime()
    {
        Assert.Equal(ResumeCompaction.HourCache, ResumeCompaction.CacheLifeOf(
            [Call(Now, 1000, cache: "5m", id: "a"), Call(Now, 1000, cache: "1h", id: "b"), Call(Now, 1000, cache: "", id: "c")]));
        Assert.Equal(ResumeCompaction.MinutesCache, ResumeCompaction.CacheLifeOf(
            [Call(Now, 1000, cache: "1h", id: "a"), Call(Now, 1000, cache: "5m", id: "b")]));
    }

    [Fact]
    public void A_transcript_that_never_says_falls_back_to_the_hour() =>
        Assert.Equal(ResumeCompaction.HourCache, ResumeCompaction.CacheLifeOf([Call(Now, 1000, cache: ""), Prompt]));

    // Big and dear but judged warm: not compacted, and the resume's first call is watched to check the guess.
    [Fact]
    public void A_big_warm_session_is_watched_instead() =>
        Assert.Equal(ResumeCompaction.Verdict.WatchWarm, ResumeCompaction.VerdictOf([Call(Now - TimeSpan.FromMinutes(20), 300_000)], Now));

    [Fact]
    public void A_small_session_is_left_alone() =>
        Assert.Equal(ResumeCompaction.Verdict.Leave, ResumeCompaction.VerdictOf([Call(Now - TimeSpan.FromMinutes(20), 50_000)], Now));

    // Task f6fc30fc: after a Claude account switch a big session last called under the old account is cold, though its
    // call is inside the hour, so it is compacted before a wake; one called after the switch is still watched as warm.
    [Fact]
    public void A_big_session_last_called_before_an_account_switch_is_compacted()
    {
        var switched = Now - TimeSpan.FromMinutes(10);

        Assert.Equal(ResumeCompaction.Verdict.Compact,
            ResumeCompaction.VerdictOf([Call(Now - TimeSpan.FromMinutes(20), 300_000)], Now, cacheSince: switched));
        Assert.Equal(ResumeCompaction.Verdict.WatchWarm,
            ResumeCompaction.VerdictOf([Call(Now - TimeSpan.FromMinutes(5), 300_000)], Now, cacheSince: switched));
    }

    // A first call that wrote most of its prompt found no cache; one that read most of it did.
    [Fact]
    public void The_first_call_after_the_resume_tells_cold_from_warm()
    {
        string[] lines = [Call(Now - TimeSpan.FromMinutes(20), 300_000, id: "old"), Call(Now + TimeSpan.FromSeconds(30), 300_000, id: "cold", written: 280_000)];
        Assert.True(ResumeCompaction.WasCold(ResumeCompaction.FirstCallAfter(lines, Now).Value));
        Assert.False(ResumeCompaction.WasCold(ResumeCompaction.LastCall([Call(Now, 300_000, id: "warm")]).Value));
    }

    [Fact]
    public void No_call_yet_after_the_resume_is_none() =>
        Assert.Equal(Maybe<UsageCall>.None, ResumeCompaction.FirstCallAfter([Call(Now - TimeSpan.FromMinutes(1), 300_000)], Now));

    [Fact]
    public void The_compaction_runs_in_print_mode_on_sonnet() =>
        Assert.Equal(["-p", "--resume", "abc", "/compact", "--model", "sonnet"], ResumeCompaction.Arguments("abc"));

    [Fact]
    public void The_boundary_written_by_this_compaction_gives_its_sizes() =>
        Assert.Equal((202_473L, 15_414L),
            ResumeCompaction.Boundary([Prompt, BoundaryLine(Now + TimeSpan.FromSeconds(20), 202_473, 15_414), Prompt], Now).Value);

    // A boundary from an earlier compaction is not this one's: Claude Code said "Not enough messages to compact" or failed.
    [Fact]
    public void An_older_boundary_is_not_reported() =>
        Assert.Equal(Maybe<(long, long)>.None, ResumeCompaction.Boundary([BoundaryLine(Now - TimeSpan.FromHours(3), 300_000, 20_000)], Now));

    [Fact]
    public void The_newest_boundary_wins() =>
        Assert.Equal((90_000L, 9_000L), ResumeCompaction.Boundary(
            [BoundaryLine(Now + TimeSpan.FromSeconds(5), 50_000, 5_000), BoundaryLine(Now + TimeSpan.FromSeconds(9), 90_000, 9_000)], Now).Value);

    [Fact]
    public void The_note_rounds_to_thousands() =>
        Assert.Equal("Its conversation was compacted first, from 202K to 15K tokens, so the resume did not resend all of it.",
            ResumeCompaction.Note(202_473, 15_414));

    // Task 9368d342: said in the thread before a message's wake compacts the session, so the slow reply is explained.
    [Fact]
    public void The_announcement_says_why_the_reply_is_slow() =>
        Assert.Equal("The session's conversation is 312K tokens and has gone cold, so it is compacted before it reads this. "
            + "The reply may take a minute or two longer.", ResumeCompaction.Announcement(311_800));

    // --- the size past the last call (task d0f0c630) ----------------------------------------------------------------

    // What one wake refused by the usage limit appends, cut down from 94d9e1ac (2026-11-29): the hook output and the
    // instructions as attachment lines of `bytes` in all, the prompt, and the `<synthetic>` refusal CallOf skips.
    static IEnumerable<string> RefusedWake(int bytes) =>
    [
        "{\"type\":\"attachment\",\"attachment\":{\"type\":\"instructions\",\"content\":\"" + new string('x', bytes) + "\"}}",
        Prompt,
        "{\"type\":\"assistant\",\"isApiErrorMessage\":true,\"message\":{\"id\":\"e\",\"model\":\"<synthetic>\",\"usage\":{\"input_tokens\":0}}}",
    ];

    // The copies of a request Claude Code writes beside the conversation: not what the model reads again.
    static string RequestBlob(int bytes) => "{\"type\":\"api-request-blob\",\"hash\":\"h\",\"message\":\"" + new string('y', bytes) + "\"}";

    static string Request(string model) => "{\"type\":\"api-request\",\"id\":\"r\",\"params\":{\"model\":\"" + model + "\",\"max_tokens\":128000}}";

    static string[] Refusals(int wakes, int bytes) => Enumerable.Range(0, wakes).SelectMany(_ => RefusedWake(bytes)).ToArray();

    // 94d9e1ac: 19 refused wakes and never one billed call, yet its resume sent 178K. The old rule saw no call and left it.
    [Fact]
    public void A_conversation_built_up_by_refused_wakes_alone_is_compacted() =>
        Assert.True(Wanted([Prompt, Request("claude-fable-5-2"), .. Refusals(19, 45_000)]));

    // The model of such a conversation comes from the request a refused wake sent: a Sonnet one is not worth compacting.
    [Fact]
    public void Its_model_comes_from_the_request_it_sent() =>
        Assert.False(Wanted([Prompt, Request("claude-sonnet-5-5"), .. Refusals(19, 45_000)]));

    // No request either: nothing says the model, so it is priced as Opus and counts as dear (ClaudePrices' fallback).
    [Fact]
    public void An_unknown_model_counts_as_dear() =>
        Assert.True(Wanted([Prompt, .. Refusals(19, 45_000)]));

    // A few refused wakes on a fresh session are small, and are left alone.
    [Fact]
    public void A_few_refused_wakes_are_small() =>
        Assert.False(Wanted([Prompt, Request("claude-opus-5-5"), .. Refusals(2, 40_000)]));

    // 51d42e54: a call just under the line, then refused wakes: the size is the call plus what they added.
    [Fact]
    public void Refused_wakes_after_the_last_call_add_to_its_size()
    {
        var call = Call(Now - TimeSpan.FromHours(20), 120_000);
        Assert.False(Wanted(call));
        Assert.True(Wanted([call, .. Refusals(5, 40_000)]));
        Assert.Equal(120_000 + 5 * 40_000 / ResumeCompaction.BytesPerToken, ResumeCompaction.SizeOf([call, .. Refusals(5, 40_000)]).Prompt, tolerance: 1_000);
    }

    // The request copies are not the conversation: a megabyte of them adds nothing.
    [Fact]
    public void Request_copies_are_not_counted() =>
        Assert.False(Wanted([Call(Now - TimeSpan.FromHours(20), 120_000), .. Enumerable.Repeat(RequestBlob(200_000), 5)]));

    // A call still inside its cache's life stays warm, however much was added after it: watched, not compacted.
    [Fact]
    public void A_grown_conversation_with_a_warm_last_call_is_watched() =>
        Assert.Equal(ResumeCompaction.Verdict.WatchWarm,
            ResumeCompaction.VerdictOf([Call(Now - TimeSpan.FromMinutes(20), 120_000), .. Refusals(5, 40_000)], Now));

    // After a compaction the size counts from its summary: a retry refused once more stays small, and is not compacted
    // again (review of task c14566d4); refused wakes enough to build it up again make it big again.
    [Fact]
    public void After_a_compaction_the_size_counts_from_its_summary()
    {
        string[] compacted = [Call(Now - TimeSpan.FromHours(3), 300_000), BoundaryLine(Now - TimeSpan.FromHours(2), 300_000, 20_000)];
        Assert.Equal(20_000 + 40_000 / ResumeCompaction.BytesPerToken, ResumeCompaction.SizeOf([.. compacted, .. Refusals(1, 40_000)]).Prompt, tolerance: 500);
        Assert.False(Wanted([.. compacted, .. Refusals(1, 40_000)]));
        Assert.True(Wanted([.. compacted, .. Refusals(20, 40_000)]));
    }

    // A screenshot sent in a refused message is a megabyte of base64 but about 1.6K tokens to the model: not big.
    [Fact]
    public void A_picture_counts_as_a_picture_not_its_bytes()
    {
        var picture = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\""
            + new string('A', 1_000_000) + "\"}},{\"type\":\"text\",\"text\":\"look\"}]}}";
        var size = ResumeCompaction.SizeOf([Call(Now - TimeSpan.FromHours(3), 100_000), picture]);
        Assert.InRange(size.Prompt, 101_600, 101_700);
        Assert.False(Wanted(Call(Now - TimeSpan.FromHours(3), 100_000), picture));
    }

    // A tool's result is in the line twice, once for the model and once as Claude Code's own toolUseResult (a picture a
    // tool read as {"type":"image","file":{"base64":...}} there): only the model's copy counts.
    [Fact]
    public void Claude_Codes_own_copy_of_a_tool_result_is_not_counted()
    {
        var picture = new string('A', 1_000_000);
        var result = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t\",\"content\":[{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\""
            + picture + "\"}}]}]},\"toolUseResult\":{\"type\":\"image\",\"file\":{\"base64\":\"" + picture + "\",\"type\":\"image/png\"}}}";
        Assert.InRange(ResumeCompaction.SizeOf([Call(Now - TimeSpan.FromHours(3), 100_000), result]).Prompt, 101_600, 101_700);
    }

    // HasAnchor, the cheap check the caller reads further back by, agrees with SizeOf.
    [Fact]
    public void HasAnchor_agrees_with_SizeOf()
    {
        string[] none = [Prompt, .. Refusals(3, 1_000)];
        string[] call = [Call(Now, 1_000), .. Refusals(3, 1_000)];
        Assert.Equal(ResumeCompaction.SizeOf(none).Anchored, ResumeCompaction.HasAnchor(none));
        Assert.Equal(ResumeCompaction.SizeOf(call).Anchored, ResumeCompaction.HasAnchor(call));
        Assert.True(ResumeCompaction.HasAnchor([BoundaryLine(Now, 1, 1)]));
    }

    // Anchored says whether the lines hold where the size starts, so the caller reads further back when they do not.
    [Fact]
    public void Anchored_says_whether_the_lines_hold_a_call_or_a_compaction()
    {
        Assert.False(ResumeCompaction.SizeOf([Prompt, .. Refusals(3, 1_000)]).Anchored);
        Assert.True(ResumeCompaction.SizeOf([Call(Now, 1_000), .. Refusals(3, 1_000)]).Anchored);
        Assert.True(ResumeCompaction.SizeOf([BoundaryLine(Now, 300_000, 20_000), Prompt]).Anchored);
    }

    // A click's resume carries no message, so its line speaks of the window, not a reply.
    [Fact]
    public void The_click_announcement_says_why_the_window_is_slow() =>
        Assert.Equal("The session's conversation is 312K tokens and has gone cold, so it is compacted before it opens. "
            + "Its window may take a minute or two longer to come.", ResumeCompaction.ClickAnnouncement(311_800));
}
