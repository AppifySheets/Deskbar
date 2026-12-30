using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A CLAUDE SESSION SPENT, READ FROM ITS TRANSCRIPT (task b0fd7957, Petre: "measure how much each chat window consumes,
// how many tokens", then "i want to calculate tokens and prices per task ... so i do an analysis later").
//
// Every API call Claude Code makes is written to the session's transcript (~/.claude/projects/<folder>/<session>.jsonl, and
// a helper agent's calls to files under <session>/subagents, SubagentFiles) as one or more `assistant` lines carrying the response's `usage`:
//
//   {"type":"assistant","timestamp":"...","requestId":"req_...","message":{"id":"msg_...","model":"claude-opus-5-5",
//    "usage":{"input_tokens":2,"cache_creation_input_tokens":24420,"cache_read_input_tokens":35564,"output_tokens":364,
//             "cache_creation":{"ephemeral_1h_input_tokens":24420,"ephemeral_5m_input_tokens":0},"speed":"standard"}}}
//
// MEASURED on 2026-11-28 (Claude Code 2.1.332), and why the parser looks the way it does:
//   * One response is written as several lines, one per content block (thinking, text, each tool call), and every one of
//     them repeats the SAME usage. Summing lines counts a call two to five times, so a call is keyed by message id plus
//     request id (UsageCall.Key) and the caller keeps the first of each key.
//   * A forked or resumed session's transcript can repeat lines of the session it came from, under the same keys, which
//     the same dedup absorbs when both belong to one task.
//   * A refused call (the usage limit, an API error) is written as an assistant line with model "<synthetic>" or
//     isApiErrorMessage; it cost nothing and is skipped.
//   * cache_creation splits the written tokens by cache lifetime, and the two are priced differently (ClaudePrices). An
//     older line without the split counts all of cache_creation_input_tokens as the 5-minute kind.
//
// A COMPACTION'S OWN CALL is no `assistant` line (Deskbar task ee8fa37d). Claude Code writes it to
// <session>/subagents/model-calls/calls.jsonl.record as three lines, each the parent of the next: `sent` with the model,
// the prompt it was asked with, and `came` with the usage once the reply is in (shortened here):
//
//   {"uuid":"u1","agentId":"model-calls","type":"attachment","attachment":{"type":"model_call","source":"compact","sent":{"model":"claude-opus-5-5"}}}
//   {"uuid":"u2","parentUuid":"u1","agentId":"model-calls","type":"user","message":{...}}
//   {"parentUuid":"u2","agentId":"model-calls","type":"attachment","timestamp":"...",
//    "attachment":{"type":"model_call","source":"compact","came":{"requestId":"req_...","isAnswered":true,"usage":{...}}}}
//
// Measured 2026-12-22 in 14 such files, 22 calls (Claude Code 2.1.346 to 2.1.354):
//   * An automatic compaction is prepared ahead: the call runs at about 320K of context, and the compact_boundary follows
//     when the context fills up, minutes or hours later, or never. So calls and boundaries do not pair up in a range.
//   * Most read the session's warm cache and wrote next to nothing. One ran cold and wrote 319,630 tokens.
//   * One run by `claude -p` reads none of the session's cache: it sent about 130K as plain input and wrote about 29K.
//   * A subagent's compaction is in its session's record too: `sent.from.runs` names the agent (4 of the files).
//   * `came` has no usage when the call failed. Three were refused with status 429, which costs nothing, and one was aborted
//     by the session's end, whose cost nobody recorded. Both are left out.
//
// Pure: lines in, calls out. ClaudeSessions does the file reading (incrementally, from the last whole line it read).

/// <summary>
/// One API call a session made, as its transcript recorded it: when, on which model, and the four kinds of tokens. Written
/// is split by cache lifetime because a 1-hour write costs more than a 5-minute one (<see cref="ClaudePrices"/>).
/// </summary>
public sealed record UsageCall(
    string Key, DateTimeOffset At, string Model, long Input, long Written5m, long Written1h, long Read, long Output, bool Fast,
    bool Compaction = false, string? Helper = null)
{
    // Helper: the id of the helper agent whose own transcript holds the call; null for the session's own. Attribution ties
    // such a call to the turn that started the helper, not the one running meanwhile (ClaudeTurns.HelpersOf, report #213).
    // Compaction: Claude Code's own call that summarizes a context (the session's or a subagent's), not one the session's work made (the header). It is
    // spend like any other, but no reload and no step of a wake.

    /// <summary>The tokens written to the prompt cache, of both lifetimes.</summary>
    public long Written => Written5m + Written1h;

    /// <summary>The whole prompt the call sent: what the context held at that moment.</summary>
    public long Prompt => Input + Written + Read;

    /// <summary>Every token of the call, prompt and output.</summary>
    public long Tokens => Prompt + Output;

    /// <summary>What the call would cost at Anthropic's API list prices, in US dollars.</summary>
    public decimal Dollars => ClaudePrices.DollarsOf(this);
}

/// <summary>One compaction as a transcript records it: the line's uuid, when, the context's tokens before it (0 when not said), and whether Claude Code ran it by itself.</summary>
public sealed record CompactBoundary(string Key, DateTimeOffset At, long Before, bool Automatic = false);

public static class ClaudeUsage
{
    /// <summary>
    /// The calls in these transcript lines, each once, in the order first seen. Lines that are not an assistant response
    /// with usage (user turns, tool results, hook notes, refused calls, broken lines) are skipped.
    /// </summary>
    public static IReadOnlyList<UsageCall> CallsOf(IEnumerable<string> lines) =>
        lines.Aggregate((Calls: System.Collections.Immutable.ImmutableList<UsageCall>.Empty, Models: NoModels), (state, line) =>
                line.Contains(ModelCallsTag, StringComparison.Ordinal)
                    ? ModelCallOf(line, state.Models) is var (call, models) && call.HasValue ? (state.Calls.Add(call.Value), models) : (state.Calls, models)
                    : CallOf(line) is { HasValue: true } found ? (state.Calls.Add(found.Value), state.Models)
                    : state)
            .Calls.DistinctBy(call => call.Key).ToArray();

    // How every line of the model-calls record marks itself (the header).
    const string ModelCallsTag = "\"agentId\":\"model-calls\"";

    static readonly System.Collections.Immutable.ImmutableDictionary<string, string> NoModels =
        System.Collections.Immutable.ImmutableDictionary<string, string>.Empty;

    // One line of the model-calls record. `models` names, for each line of a call still open, the model it was sent to: the
    // `sent` line puts it there, each child line takes it over under its own uuid, and `came` ends the chain and is the call.
    // Only a compaction's: no other source was seen, and one that is written as an assistant line too would count twice.
    static (Maybe<UsageCall> Call, System.Collections.Immutable.ImmutableDictionary<string, string> Models) ModelCallOf(
        string line, System.Collections.Immutable.ImmutableDictionary<string, string> models)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (Maybe<UsageCall>.None, models);
            var parent = Text(root, "parentUuid") ?? "";
            var attachment = root.TryGetProperty("attachment", out var found) && found.ValueKind == JsonValueKind.Object
                && Text(found, "type") == "model_call" && Text(found, "source") == "compact" ? found : default;
            if (Child(attachment, "came") is { ValueKind: JsonValueKind.Object } came)
                return (Child(came, "usage") is { ValueKind: JsonValueKind.Object } usage
                    && Text(came, "requestId") is { Length: > 0 } request
                    && Text(root, "timestamp") is { } stamp
                    && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                        // A record whose `sent` line is missing still counts, at the price an unknown model gets (ClaudePrices).
                        ? Maybe.From(Built("compact|" + request, at.ToUniversalTime(), models.GetValueOrDefault(parent, "unknown"), usage) with { Compaction = true })
                        : Maybe<UsageCall>.None, models.Remove(parent));
            var model = Child(attachment, "sent") is { ValueKind: JsonValueKind.Object } sent ? Text(sent, "model") : models.GetValueOrDefault(parent);
            return (Maybe<UsageCall>.None, model is not null && Text(root, "uuid") is { } uuid ? models.Remove(parent).SetItem(uuid, model) : models);
        }
        catch (JsonException)
        {
            return (Maybe<UsageCall>.None, models);
        }
    }

    static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    /// <summary>
    /// The call one transcript line records, or none when the line is not a billed assistant response. The cheap string
    /// test first: most lines (tool results, user turns) are skipped without parsing them as JSON.
    /// </summary>
    public static Maybe<UsageCall> CallOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"usage\"", StringComparison.Ordinal)
            || !line.Contains("\"assistant\"", StringComparison.Ordinal))
            return Maybe<UsageCall>.None;
        try
        {
            using var document = JsonDocument.Parse(line);
            return CallOf(document.RootElement);
        }
        catch (JsonException)
        {
            // A line cut off mid-write (the session is still writing it) or damaged: skipped like ClaudeTranscript does.
            return Maybe<UsageCall>.None;
        }
    }

    static Maybe<UsageCall> CallOf(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && Text(root, "type") == "assistant"
        && !Flag(root, "isApiErrorMessage")
        && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
        && Text(message, "id") is { Length: > 0 } id
        && Text(message, "model") is { Length: > 0 } model && model != "<synthetic>"
        && message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
        && Text(root, "timestamp") is { } stamp
        && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? Built(id + "|" + Text(root, "requestId"), at.ToUniversalTime(), model, usage) with { Helper = Flag(root, "isSidechain") ? Text(root, "agentId") : null }
            : Maybe<UsageCall>.None;

    // The usage object as a call. Without the cache_creation split, every written token counts as the cheaper 5-minute kind.
    static UsageCall Built(string key, DateTimeOffset at, string model, JsonElement usage)
    {
        var written = Number(usage, "cache_creation_input_tokens");
        var split = usage.TryGetProperty("cache_creation", out var lifetimes) && lifetimes.ValueKind == JsonValueKind.Object;
        var hour = split ? Number(lifetimes, "ephemeral_1h_input_tokens") : 0;
        var minutes = split ? Number(lifetimes, "ephemeral_5m_input_tokens") : written;
        return new UsageCall(key, at, model, Number(usage, "input_tokens"), minutes, hour,
            Number(usage, "cache_read_input_tokens"), Number(usage, "output_tokens"), Text(usage, "speed") == "fast");
    }

    // How a compaction's boundary line marks itself (the same test as BriefingInTranscript's BoundaryTag): the key and
    // value together, so a user line that only quotes the word, whose quotes are escaped, does not match.
    const string BoundaryTag = "\"subtype\":\"compact_boundary\"";

    /// <summary>
    /// The keys of the first call after each compact_boundary in these lines (Deskbar task 55a27e9a). A compaction swaps the
    /// context for a shorter one, and the call after it writes that whole context to the cache: 114K on 2026-12-12 after an
    /// auto-compaction of 368K down to 57K. That is the compaction working, not a context gone cold, so the usage alarm's
    /// reload storm leaves it out. <paramref name="pending"/> says a boundary was read before these lines whose call had not
    /// been written yet; the Pending returned says the same for the next lines (a transcript is read as it grows).
    /// </summary>
    /// <remarks>
    /// Measured 2026-12-12 (session 6cf38599): the auto-compaction wrote its boundary at 13:09:12 with "precomputed":true and
    /// no call of its own, then about 140 lines of attachments and the summary, then the first call at 13:09:22. So the
    /// first billed assistant line after the boundary is the one, however far down it is.
    /// </remarks>
    public static (IReadOnlyList<string> Keys, bool Pending) FirstCallsAfterCompaction(IEnumerable<string> lines, bool pending)
    {
        var (keys, stillPending) = lines.Aggregate((Keys: System.Collections.Immutable.ImmutableList<string>.Empty, Pending: pending),
            (state, line) =>
                line.Contains(BoundaryTag, StringComparison.Ordinal) ? (state.Keys, true)
                // Only parsed while a boundary waits for its call, so the rest of the transcript costs one flag test a line.
                : state.Pending && CallOf(line) is { HasValue: true } call ? (state.Keys.Add(call.Value.Key), false)
                : state);
        return (keys, stillPending);
    }

    /// <summary>
    /// The compactions these transcript lines record, each once (Deskbar-reports #188): Claude Code writes a compact_boundary
    /// for its own auto-compaction, for a /compact typed in the session and for the one Deskbar runs before a resume alike. A
    /// subagent's (isSidechain) are left out, since they are not the session's own context. A line without a time is skipped.
    /// </summary>
    public static IReadOnlyList<CompactBoundary> CompactionsOf(IEnumerable<string> lines) =>
        lines.Where(line => line.Contains(BoundaryTag, StringComparison.Ordinal))
            .Select(CompactionOf).Where(found => found.HasValue).Select(found => found.Value)
            .DistinctBy(found => found.Key).ToArray();

    static Maybe<CompactBoundary> CompactionOf(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && Text(root, "subtype") == "compact_boundary"
                && !Flag(root, "isSidechain")
                && Text(root, "timestamp") is { } stamp
                && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                    ? Maybe.From(root.TryGetProperty("compactMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                        ? new CompactBoundary(Text(root, "uuid") ?? stamp, at.ToUniversalTime(), Number(meta, "preTokens"), Text(meta, "trigger") == "auto")
                        : new CompactBoundary(Text(root, "uuid") ?? stamp, at.ToUniversalTime(), 0))
                    : Maybe<CompactBoundary>.None;
        }
        catch (JsonException)
        {
            // A line cut off mid-write: the next read has it whole.
            return Maybe<CompactBoundary>.None;
        }
    }

    static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    static long Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)
            ? Math.Max(0, n)
            : 0;
}

/// <summary>
/// Anthropic's API list prices per model, in US dollars per million tokens (task b0fd7957). A subscription is not billed per
/// token, so this is what the tokens WOULD cost on the API: the one common measure across models, and the closest proxy
/// for what uses up the plan's limits.
/// </summary>
/// <remarks>
/// Taken from the Claude API reference bundled with Claude Code 2.1.332 (models table cached 2026-11-03), and the 5.6 rows, which
/// cost what the 5.5 ones do, from 2.1.355's (cached 2026-12-10), not from memory:
/// input and output per model; cache reads at 0.1x input except where the reference names a price (Fable 5.2 and Opus 5.5
/// $0.20, Fable 5.1 $0.25, Fable 5 $1, Sonnet 5.5 $0.10); cache writes at 1.25x input for the 5-minute lifetime and 2x for
/// the 1-hour one; fast mode at 2x (Opus 5.5 $8/$40, Fable 5.2 $16/$80). Haiku 5.5 costs five times as much past a
/// 100K prompt ($0.50/$2.50). Its cache read is not listed and is taken as 0.1x. A model this table does not know is priced as the
/// current model of its family, and one of no known family as Opus 5.6, so a new model still counts, roughly. When
/// Anthropic changes a price, change the row: stored task costs keep the dollars they were computed with.
/// </remarks>
public static class ClaudePrices
{
    /// <summary>One model's rates per million tokens: input, output and cache read.</summary>
    public sealed record Rate(decimal Input, decimal Output, decimal Read);

    // Matched as a substring of the model id, so a platform prefix ("anthropic.", "us.anthropic.") or a date suffix
    // ("-20251101") does not stop the match, but NOT where a further version number follows (VersionContinues): "opus-5"
    // must not price "opus-5-6" or an unknown "opus-5-7", which goes to its family's current model instead.
    static readonly IReadOnlyList<(string Id, Rate Rate)> Rates =
    [
        ("fable-5-2", new(8m, 40m, 0.20m)), ("mythos-5-2", new(8m, 40m, 0.20m)),
        ("fable-5-1", new(10m, 50m, 0.25m)), ("mythos-5-1", new(10m, 50m, 0.25m)),
        ("fable-5", new(10m, 50m, 1m)), ("mythos-5", new(10m, 50m, 1m)),
        ("opus-5-6", new(4m, 20m, 0.20m)), ("opus-5-5", new(4m, 20m, 0.20m)), ("opus-5", new(5m, 25m, 0.5m)),
        ("opus-4-8", new(5m, 25m, 0.5m)), ("opus-4-7", new(5m, 25m, 0.5m)), ("opus-4-6", new(5m, 25m, 0.5m)),
        ("opus-4-5", new(5m, 25m, 0.5m)), ("opus-4-1", new(15m, 75m, 1.5m)), ("opus-4", new(15m, 75m, 1.5m)),
        ("3-opus", new(15m, 75m, 1.5m)),
        ("sonnet-5-6", new(2m, 10m, 0.10m)), ("sonnet-5-5", new(2m, 10m, 0.10m)), ("sonnet-5", new(2m, 10m, 0.2m)),
        ("sonnet-4-6", new(3m, 15m, 0.3m)), ("sonnet-4-5", new(3m, 15m, 0.3m)), ("sonnet-4", new(3m, 15m, 0.3m)),
        ("3-7-sonnet", new(3m, 15m, 0.3m)), ("3-5-sonnet", new(3m, 15m, 0.3m)),
        ("haiku-5-5", new(0.10m, 0.50m, 0.01m)), ("haiku-4-5", new(1m, 5m, 0.1m)),
        ("3-5-haiku", new(0.80m, 4m, 0.08m)), ("3-haiku", new(0.25m, 1.25m, 0.03m)),
    ];

    // The current model of each family, for an id the table does not know.
    static readonly IReadOnlyList<(string Family, string Id)> Families =
        [("fable", "fable-5-2"), ("mythos", "mythos-5-2"), ("opus", "opus-5-6"), ("sonnet", "sonnet-5-6"), ("haiku", "haiku-5-5")];

    // A row's id matches only where no "-<one or two digits>" follows it: that would be a minor version the row is not.
    // An eight-digit date suffix is not a version.
    const string VersionContinues = @"(?!-\d{1,2}(?!\d))";

    // Haiku 5.5's long-prompt rate, past HaikuLongPrompt tokens of prompt.
    static readonly Rate HaikuLong = new(0.50m, 2.50m, 0.05m);
    const long HaikuLongPrompt = 100_000;

    /// <summary>The rates a model id is priced at (see the remarks for an id the table does not know).</summary>
    public static Rate RateOf(string model)
    {
        var id = model.ToLowerInvariant();
        return Rates.Where(r => Regex.IsMatch(id, Regex.Escape(r.Id) + VersionContinues)).Select(r => r.Rate).FirstOrDefault()
            ?? Families.Where(f => id.Contains(f.Family, StringComparison.Ordinal))
                .Select(f => Rates.First(r => r.Id == f.Id).Rate).FirstOrDefault()
            ?? Rates.First(r => r.Id == "opus-5-6").Rate;
    }

    /// <summary>What one call would cost on the API, in US dollars.</summary>
    public static decimal DollarsOf(UsageCall call)
    {
        var rate = CallRate(call);
        var perMillion = call.Input * rate.Input + call.Written5m * rate.Input * 1.25m + call.Written1h * rate.Input * 2m
            + call.Read * rate.Read + call.Output * rate.Output;
        return perMillion / 1_000_000m * (call.Fast ? 2m : 1m);
    }

    /// <summary>
    /// The part of <see cref="DollarsOf"/> that paid for cache reads. The usage meter barely moves on reads (measured
    /// 2026-11-29, UsageReckoning's header), so the dead reckoning leaves this part out.
    /// </summary>
    public static decimal ReadDollarsOf(UsageCall call) =>
        call.Read * CallRate(call).Read / 1_000_000m * (call.Fast ? 2m : 1m);

    // The rate one call is priced at: its model's, or Haiku 5.5's long-prompt rate past HaikuLongPrompt.
    static Rate CallRate(UsageCall call) =>
        call.Model.Contains("haiku-5-5", StringComparison.OrdinalIgnoreCase) && call.Prompt > HaikuLongPrompt
            ? HaikuLong
            : RateOf(call.Model);
}
