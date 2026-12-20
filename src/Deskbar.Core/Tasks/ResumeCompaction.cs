using System.Globalization;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// COMPACTING A BIG, COLD SESSION BEFORE THE KEEPER RESUMES IT (task c14566d4, a subtask of the 64% limit spike, 2026-11-29).
//
// WHY. A session idle for more than an hour has lost its prompt cache, so the first call of a resume sends the whole
// conversation again and writes it to the cache at the 1-hour price, twice the model's input price. Measured on the morning
// of 2026-11-29: 21 limit resumes of sessions holding 100K to 500K tokens used 40% of a 5-hour window, their first calls
// alone a third. Compacting first replaces the conversation with a summary, so the resume's first call is small.
//
// HOW (measured 2026-11-29 on Claude Code 2.1.332, probes in this task's job folder):
//   * `claude -p --resume <id> /compact --model sonnet` compacts a STOPPED session in the foreground and exits. The session
//     keeps its id (the compact_boundary line and the summary are appended to the same transcript), and the next resume
//     carries on from the summary. Only SessionStart hooks fire (sources "resume" and "compact"): no UserPromptSubmit and
//     no Stop, so Deskbar does not take "/compact" for a reply and starts no comment waiter.
//   * The compaction call itself is not written as an assistant line, so it is not in the task's cost; its size is in the
//     compact_boundary's compactMetadata (preTokens, postTokens), which Boundary reads back for the thread's line.
//   * Cold, it is billed mostly as PLAIN input, not as a cache write: a 202K-token conversation compacted on Sonnet 5.5 sent
//     156K tokens as input and 38K as a 5-minute write, wrote 2.8K tokens of summary, took 22 s and cost $0.44, leaving
//     15K tokens. A warm one (57K) read its cache and cost $0.03.
//   * Done on the session's own Opus or Fable model it would cost two or four times that, so it runs on Sonnet (CompactModel,
//     1M context, so even a 500K conversation fits); the resume after it runs on whatever the session runs on.
//
// THE ARITHMETIC that sets the rule below, for a conversation of P tokens on a model whose input costs r per token:
//   without: the first call writes P at 2r.
//   with:    Sonnet reads P at about $2 per million, then the first call writes about Kept (the ~55K of system prompt,
//            tools and CLAUDE.md every call carries, plus the ~15K summary) at 2r.
// On Opus 5.5 ($4) a 300K session's first call falls from $2.40 to $0.60 + $0.56 = $1.16; on Fable 5.2 ($8) from $4.80 to
// $0.60 + $1.12 = $1.72. Every later cold wake of that session is small too, since its conversation stays compacted.
// Below about 100K, or on a Sonnet or Haiku session, the compaction costs about what it saves, and the session loses detail
// for nothing; hence BigPrompt and CheaperModelOnly.
//
// THE RULE (VerdictOf): the conversation a resume would send, read from the session's transcript (SizeOf), is
//   * cold: its last billed call older than the cache the session keeps (CacheLifeOf: an hour for the 1-hour kind Claude
//     Code writes today), or no billed call at all since it began or was compacted, so nothing of it was ever cached,
//   * big:  at least BigPrompt tokens,
//   * on a model whose input costs at least twice CompactModel's (Opus and Fable today).
//
// WHAT "THE SIZE" IS (task d0f0c630, measured after the 16:21 early lift of 2026-11-29). The last billed call's prompt is
// where the size starts, but it is not all of it: every wake after that call appends to the conversation, and a wake
// refused by the usage limit appends without billing anything. Each refused wake adds the SessionStart and
// UserPromptSubmit hook output and the instructions attachment, 30K to 70K characters, and the refused call is a
// `<synthetic>` line CallOf skips. Two sessions showed what that costs once the hold lifted:
//   * 94d9e1ac (19 refused wakes, never one billed call): the old rule saw no call, so Leave. Its resume's first call
//     wrote 142K and sent 178K, all of it built up from those wakes.
//   * 51d42e54 (last billed call 161.8K on Fable, a day old, then 1.18 MB of refused wakes): the call lay outside the 256
//     KB tail the caller read, so Leave again. Its resume sent 194.9K, 159K of it written cold.
// So SizeOf adds what the conversation grew by after its anchor (the last billed call, or the compaction's summary when a
// compaction came after it), estimated from the bytes of the conversation's own lines (user, assistant, attachment,
// system) at BytesPerToken. The request copies Claude Code also writes (api-request-blob, -shape, api-request) and its
// bookkeeping lines are not the conversation and are not counted. The caller reads further back than the tail when the
// tail holds no anchor (ClaudeSessions.ReadBack), so a call far back still sets the base.
// A RESUMED COPY NEEDS NO FOLLOWING: resuming an ended session starts a copy under a new id, and its transcript carries
// every line of the one it continues, rewritten to the new id (measured on ee110e3f, a copy of 94d9e1ac, and 16b5d62d, a
// copy of 51d42e54, whose copied lines include its parent's last billed call). The copy's own transcript is enough.
//
// THE CALLER (ClaudeSessions.Wake) runs it inside the keeper's one queue slot, after the `claude stop` of a restart and
// before the resume, so the cap on running sessions still holds and two runs of claude never touch one session at once.
// A compaction that fails or times out changes nothing: the resume goes as it always did.
//
// A MESSAGE'S WAKE (task 9368d342): the same rule before a comment, or one of Deskbar's own messages, resumes a session
// (ClaudeSessions.ResumeWith). That wake is not in the keeper's queue, so it holds the session as "being woken" across
// the compaction instead, says in the thread before compacting why the reply is slow (Announcement), reads the list again
// after it, and hands the message back to the inbox rather than resume a session that was brought back meanwhile. A
// listed idle background session with a live waiter is stopped first for it (CommentWake.Plan, compactFirst). A CLICK'S
// resume (ClaudeSessions.WakeNow) compacts the same way, announced with ClickAnnouncement; a session brought back during
// it is not resumed but looked for, so the click still gets its window. Every Deskbar nudge (stalled ask, watch, deploy
// check, deploy notice, Reevaluate, a question written afresh) rides the message's wake through CommentWaker.
public static class ResumeCompaction
{
    /// <summary>The smallest prompt, in tokens, of a session's last call that makes it worth compacting (see the arithmetic).</summary>
    public const long BigPrompt = 150_000;

    // HOW LONG THE CACHE LIVES IS READ, NOT ASSUMED (Petre, 2026-11-29: what if the 1-hour rule changes?). Every call's
    // usage splits what it wrote to the cache by lifetime (cache_creation.ephemeral_1h_input_tokens and _5m_, parsed into
    // UsageCall.Written1h and Written5m), so the session's newest call that wrote anything says which cache it keeps:
    // an hour if it wrote the 1-hour kind, five minutes if only the 5-minute kind. Only a transcript that says neither
    // falls back to the hour Claude Code wrote on 2026-11-29 (CacheLifeUnknown). And the guess is checked: a resume judged
    // warm is watched until its first call, which shows whether the cache really was there (WasCold), so a change on
    // Anthropic's side shows up in the trace instead of silently costing reloads (ClaudeSessions.CheckWarmGuesses).

    /// <summary>The 1-hour cache's lifetime, which Claude Code wrote for every session on 2026-11-29.</summary>
    public static readonly TimeSpan HourCache = TimeSpan.FromHours(1);

    /// <summary>The 5-minute cache's lifetime.</summary>
    public static readonly TimeSpan MinutesCache = TimeSpan.FromMinutes(5);

    /// <summary>The lifetime assumed when no call in the transcript's tail says what it wrote.</summary>
    public static readonly TimeSpan CacheLifeUnknown = HourCache;

    // A CACHE BELONGS TO ONE CLAUDE ACCOUNT (Deskbar task f6fc30fc). Measured on 2026-12-19: the account was switched at
    // 11:55 (the week at 97% to a fresh one), and Deskbar still counted every session's cache as warm by its last call's
    // age alone. Between 11:56 and 12:09 nine wakes read only the 26K shared prefix and rewrote 1.24M tokens, about 12
    // points of the new account's window; five were keep-warm rounds. So a call made before the switch (`cacheSince`,
    // AppState.UsageAccountSince) warms nothing, however recent: every rule that asks whether a session is warm asks here.

    /// <summary>
    /// Whether a cache written by a call at <paramref name="lastAt"/> is still there at <paramref name="now"/>: younger than
    /// <paramref name="cacheLife"/>, and not made before <paramref name="cacheSince"/>, the moment the signed-in Claude
    /// account last changed (none when it has not, as far as Deskbar knows), since the new account cannot read the old
    /// one's cache.
    /// </summary>
    public static bool Warm(DateTimeOffset lastAt, TimeSpan cacheLife, DateTimeOffset now, DateTimeOffset? cacheSince = null) =>
        now - lastAt <= cacheLife && !(cacheSince is { } since && lastAt < since);

    /// <summary>
    /// How long this session's prompt cache lives, from the newest call among these lines that wrote to the cache (see
    /// the comment above): <see cref="HourCache"/> for the 1-hour kind, <see cref="MinutesCache"/> for only the 5-minute
    /// kind, else <see cref="CacheLifeUnknown"/>.
    /// </summary>
    public static TimeSpan CacheLifeOf(IReadOnlyList<string> lines) =>
        lines.Reverse().Select(ClaudeUsage.CallOf)
            .Where(call => call.HasValue && call.Value.Written > 0)
            .Select(call => call.Value.Written1h > 0 ? HourCache : MinutesCache)
            .FirstOrDefault(CacheLifeUnknown);

    /// <summary>The model the compaction runs on, by Claude Code's alias; its price is <see cref="CompactModelId"/>'s.</summary>
    public const string CompactModel = "sonnet";

    /// <summary>The model id <see cref="CompactModel"/> stands for today, to price it (ClaudePrices).</summary>
    public const string CompactModelId = "claude-sonnet-5-5";

    /// <summary>
    /// How long the compaction may take. 22 s was measured for 202K tokens; five minutes leaves room for 500K and a slow API,
    /// and a run past it is ended (ClaudeCli kills the tree) before the resume goes.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    /// <summary>The arguments that compact <paramref name="sessionId"/> in the foreground (run in the session's own folder).</summary>
    public static IReadOnlyList<string> Arguments(string sessionId) => ["-p", "--resume", sessionId, "/compact", "--model", CompactModel];

    /// <summary>
    /// The last billed call among these transcript lines (the tail, or the whole file when the tail holds none,
    /// ClaudeSessions.ReadBack), or
    /// none: also when a compaction was written after it, since the conversation is small since then whatever that call
    /// sent (review of task c14566d4: a compaction whose resume then made no call, refused by the limit say, must not be
    /// compacted again at every retry, each pass summarising the summary).
    /// </summary>
    public static Maybe<UsageCall> LastCall(IReadOnlyList<string> lines) =>
        lines.Reverse()
            .Select(line => line.Contains("\"compact_boundary\"", StringComparison.Ordinal) ? (Boundary: true, Call: Maybe<UsageCall>.None) : (Boundary: false, Call: ClaudeUsage.CallOf(line)))
            .FirstOrDefault(seen => seen.Boundary || seen.Call.HasValue, (Boundary: false, Call: Maybe<UsageCall>.None))
            .Call;

    /// <summary>
    /// The bytes of transcript line that stand for one token of prompt, to estimate what a conversation grew by after its
    /// last billed call (see "what the size is" above). Measured on 2026-11-29: the 863 KB of conversation lines 94d9e1ac
    /// built up sent 178K tokens with the system prompt (5.2 bytes a token on that alone, 4.85 on another first call of
    /// 146K); the 222 KB 51d42e54 added after its 161.8K call sent 33K more (6.7). Five errs towards big, which is the cheap
    /// side: a wrong compaction costs a Sonnet read of a conversation just under the line, a missed one a cold reload.
    /// </summary>
    public const int BytesPerToken = 5;

    /// <summary>
    /// What a transcript says about the conversation a resume would send (SizeOf): its size in tokens, estimated past the
    /// last billed call; that call (LastCall), none when there was none or a compaction came after it; the model to price
    /// it at, "" when nothing says (ClaudePrices then prices it as Opus, so it counts as dear); and whether these lines
    /// hold the anchor the size starts from (a billed call or a compaction), so a caller holding only a tail knows to read
    /// further back for it.
    /// </summary>
    public sealed record ConversationSize(long Prompt, Maybe<UsageCall> Last, string Model, bool Anchored);

    /// <summary>The size of the conversation these transcript lines hold (see "what the size is" above).</summary>
    public static ConversationSize SizeOf(IReadOnlyList<string> lines)
    {
        // The anchor: the newest line that is a billed call or a compaction, read from the end like LastCall does.
        var anchor = Enumerable.Range(0, lines.Count).Reverse()
            .Select(index => (Index: index, Boundary: IsBoundary(lines[index]), Call: IsBoundary(lines[index]) ? Maybe<UsageCall>.None : ClaudeUsage.CallOf(lines[index])))
            .FirstOrDefault(seen => seen.Boundary || seen.Call.HasValue, (Index: -1, Boundary: false, Call: Maybe<UsageCall>.None));
        var after = lines.Skip(anchor.Index + 1).Select(Kind).ToList();
        // What the conversation held at the anchor: the call's whole prompt, the summary a compaction left, or nothing.
        var start = anchor.Call.HasValue ? anchor.Call.Value.Prompt
            : anchor.Boundary ? Boundary([lines[anchor.Index]], DateTimeOffset.MinValue).Map(sizes => sizes.After).GetValueOrDefault()
            : 0;
        var grown = after.Where(line => line.Conversation).Sum(line => (long)line.Bytes) / BytesPerToken;
        // The model: the call's own, else the newest request sent since the anchor (a refused wake may still have sent one,
        // naming its model in an api-request line), else unknown.
        var model = anchor.Call.Map(call => call.Model)
            .GetValueOrDefault(() => after.Select(line => line.RequestModel).Reverse().FirstOrDefault(found => found.Length > 0, ""));
        return new ConversationSize(start + grown, anchor.Call, model, anchor.Index >= 0);
    }

    /// <summary>
    /// Whether these lines hold the anchor SizeOf counts from (a billed call, or a compaction): the cheap half of SizeOf,
    /// for a caller deciding whether to read further back (ClaudeSessions.ReadBack), which parses no other line.
    /// </summary>
    public static bool HasAnchor(IReadOnlyList<string> lines) =>
        lines.Reverse().Any(line => IsBoundary(line) || ClaudeUsage.CallOf(line).HasValue);

    static bool IsBoundary(string line) => line.Contains("\"compact_boundary\"", StringComparison.Ordinal);

    // What SizeOf needs of one line after the anchor: whether it is part of the conversation the model reads (a user,
    // assistant, attachment or system line), its size in UTF-8 bytes, and, for an api-request line, the model it asked.
    // Only the lines after the anchor are parsed, a few in an ordinary transcript; a broken line counts as nothing.
    static (bool Conversation, int Bytes, string RequestModel) Kind(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return (false, 0, "");
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            return type switch
            {
                "user" or "assistant" or "attachment" or "system" => (true, BytesOf(line, root), ""),
                "api-request" => (false, 0, RequestModelOf(root)),
                _ => (false, 0, ""),
            };
        }
        catch (JsonException)
        {
            return (false, 0, "");
        }
    }

    // A PICTURE IS NOT ITS BYTES. A screenshot sent in a message the limit refused sits in the line as base64, a megabyte
    // that BytesPerToken would read as 200K tokens, while the model reads a picture as about 1.5K (Anthropic's
    // width x height / 750, capped near 1,600 for the sizes Claude Code sends). So each base64 source's data is taken out
    // of the line's size and counted as ImageBytes instead.
    const int ImageBytes = 1_600 * BytesPerToken;

    // NOR IS CLAUDE CODE'S OWN COPY OF A TOOL RESULT. A user line holding a tool result carries it twice: in
    // message.content, which the model reads, and in a top-level toolUseResult, which only Claude Code reads (a picture a
    // tool read sits there again as {"type":"image","file":{"base64":...}}, an edit's result with the whole originalFile;
    // review of task d0f0c630, shape seen in a real transcript). So toolUseResult is not counted at all.
    static int BytesOf(string line, JsonElement root)
    {
        var copy = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("toolUseResult", out var result)
            ? System.Text.Encoding.UTF8.GetByteCount(result.GetRawText())
            : 0;
        var (data, images) = root.EnumerateObject().Where(property => property.Name != "toolUseResult")
            .Select(property => Base64Of(property.Value))
            .Aggregate((Data: 0, Images: 0), (sum, next) => (sum.Data + next.Data, sum.Images + next.Images));
        return Math.Max(0, System.Text.Encoding.UTF8.GetByteCount(line) - copy - data) + images * ImageBytes;
    }

    // The characters of base64 data in an element (each "source" object of type "base64" holding a "data" string), and
    // how many such sources there are, wherever they sit: a message's content, a tool result's, an attachment's.
    static (int Data, int Images) Base64Of(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object when element.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
                && kind.GetString() == "base64" && element.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                => (data.GetString()!.Length, 1),
            JsonValueKind.Object => element.EnumerateObject().Select(property => Base64Of(property.Value))
                .Aggregate((Data: 0, Images: 0), (sum, next) => (sum.Data + next.Data, sum.Images + next.Images)),
            JsonValueKind.Array => element.EnumerateArray().Select(Base64Of)
                .Aggregate((Data: 0, Images: 0), (sum, next) => (sum.Data + next.Data, sum.Images + next.Images)),
            _ => (0, 0),
        };

    // The model an api-request line asked for (params.model), or "" when it does not say.
    static string RequestModelOf(JsonElement root) =>
        root.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
            ? model.GetString() ?? ""
            : "";

    /// <summary>What to do before a resume: compact, or not and watch whether the "warm" guess was right, or neither.</summary>
    public enum Verdict { Leave, Compact, WatchWarm }

    /// <summary>
    /// The verdict for a resume at <paramref name="now"/> of a session whose transcript (its tail, or more when the tail
    /// holds no anchor) is <paramref name="lines"/>: <see cref="Verdict.Compact"/> when its conversation (SizeOf) is big,
    /// on a dear model and cold, its last billed call older than its cache's life (CacheLifeOf) or no billed call since it
    /// began or was compacted; <see cref="Verdict.WatchWarm"/> when big and dear but judged still warm, so the resume's
    /// first call is checked (WasCold); else <see cref="Verdict.Leave"/>.
    /// </summary>
    /// <param name="bigPrompt">The size that counts as big: BigPrompt for a task's session, ManagerCompaction.BigPrompt for
    /// the manager, whose kept part (system prompt and summary) is smaller, so compacting it pays from a smaller size.</param>
    /// <param name="cacheSince">When the signed-in Claude account last changed (AppState.UsageAccountSince): a last call
    /// before it is cold, whatever its age (task f6fc30fc, Warm).</param>
    public static Verdict VerdictOf(IReadOnlyList<string> lines, DateTimeOffset now, long bigPrompt = BigPrompt, DateTimeOffset? cacheSince = null) =>
        VerdictOf(SizeOf(lines), CacheLifeOf(lines), now, bigPrompt, cacheSince);

    /// <summary>The verdict for a size already read (see the overload on lines).</summary>
    public static Verdict VerdictOf(ConversationSize size, TimeSpan cacheLife, DateTimeOffset now, long bigPrompt = BigPrompt,
        DateTimeOffset? cacheSince = null) =>
        size.Prompt >= bigPrompt && CheaperModelOnly(size.Model)
            ? size.Last.HasValue && Warm(size.Last.Value.At, cacheLife, now, cacheSince) ? Verdict.WatchWarm : Verdict.Compact
            : Verdict.Leave;

    /// <summary>The first billed call among these lines made after <paramref name="since"/>: a resume's first call.</summary>
    public static Maybe<UsageCall> FirstCallAfter(IReadOnlyList<string> lines, DateTimeOffset since) =>
        lines.Select(ClaudeUsage.CallOf).FirstOrDefault(call => call.HasValue && call.Value.At > since, Maybe<UsageCall>.None);

    /// <summary>
    /// Whether a resume's first call found the cache gone: it wrote more of its prompt than it read. A warm one reads
    /// nearly all of it; a cold one writes nearly all of it, reading at most the system prompt and tools other sessions
    /// keep cached.
    /// </summary>
    public static bool WasCold(UsageCall first) => first.Written > first.Read;

    /// <summary>How long a resume judged warm is watched for its first call before the check is given up.</summary>
    public static readonly TimeSpan WatchWarmFor = TimeSpan.FromMinutes(30);

    // Compacting on Sonnet pays only when the session's own model costs at least twice as much per input token: for a
    // Sonnet or Haiku session the compaction costs about what the resume would (see the arithmetic above).
    static bool CheaperModelOnly(string model) =>
        ClaudePrices.RateOf(model).Input >= 2 * ClaudePrices.RateOf(CompactModelId).Input;

    /// <summary>
    /// The size before and after of the newest manual compaction in these transcript lines that was written at or after
    /// <paramref name="since"/>: what the compaction just run did, for the thread. None when it wrote no boundary (Claude
    /// Code answered "Not enough messages to compact", or an error) or the line cannot be read.
    /// </summary>
    public static Maybe<(long Before, long After)> Boundary(IReadOnlyList<string> lines, DateTimeOffset since) =>
        lines.Reverse()
            .Where(line => line.Contains("\"compact_boundary\"", StringComparison.Ordinal))
            .Select(line => BoundaryOf(line, since))
            .FirstOrDefault(boundary => boundary.HasValue, Maybe<(long, long)>.None);

    static Maybe<(long Before, long After)> BoundaryOf(string line, DateTimeOffset since)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("subtype", out var subtype) && subtype.ValueKind == JsonValueKind.String && subtype.GetString() == "compact_boundary"
                && root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                && at >= since
                && root.TryGetProperty("compactMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                && meta.TryGetProperty("preTokens", out var before) && before.TryGetInt64(out var pre)
                && meta.TryGetProperty("postTokens", out var after) && after.TryGetInt64(out var post)
                    ? (pre, post)
                    : Maybe<(long, long)>.None;
        }
        catch (JsonException)
        {
            // A line cut off mid-write or damaged: not this compaction's boundary.
            return Maybe<(long, long)>.None;
        }
    }

    /// <summary>The thread's words for a compaction from <paramref name="before"/> to <paramref name="after"/> tokens.</summary>
    public static string Note(long before, long after) =>
        $"Its conversation was compacted first, from {Thousands(before)} to {Thousands(after)} tokens, so the resume did not resend all of it.";

    /// <summary>
    /// The thread's words when a message (a comment, or one of Deskbar's) is about to wake a session of <paramref name="prompt"/>
    /// tokens that is compacted first (task 9368d342): said BEFORE the compaction, so the wait before the reply is explained
    /// while it passes, not after. "A minute or two": a 300K compaction on Sonnet was not timed, and Timeout allows more.
    /// </summary>
    public static string Announcement(long prompt) =>
        $"The session's conversation is {Thousands(prompt)} tokens and has gone cold, so it is compacted before it reads this. "
        + "The reply may take a minute or two longer.";

    /// <summary>
    /// The thread's words when a click (going to the task, `task go`, `task open-session`) resumes a session of
    /// <paramref name="prompt"/> tokens that is compacted first (task 9368d342, Petre's comment: "any interaction i have
    /// with the task that may cause it to spend a lot of tokens should go through the keeper"). A click's resume carries no
    /// message, but the user opens the session to type in it, and that first message would read the whole cold
    /// conversation. Said before the compaction, so the window that is slow to come is explained while it is awaited.
    /// </summary>
    public static string ClickAnnouncement(long prompt) =>
        $"The session's conversation is {Thousands(prompt)} tokens and has gone cold, so it is compacted before it opens. "
        + "Its window may take a minute or two longer to come.";

    static string Thousands(long tokens) => $"{Math.Round(tokens / 1000.0):0}K";
}
