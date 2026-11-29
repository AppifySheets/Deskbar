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
// THE RULE (VerdictOf): the session's last call, read from its transcript, is
//   * cold: older than the cache the session keeps (CacheLifeOf: an hour for the 1-hour kind Claude Code writes today),
//   * big:  its whole prompt at least BigPrompt tokens,
//   * on a model whose input costs at least twice CompactModel's (Opus and Fable today).
// A transcript with no billed call in its tail is not compacted: nothing says it is big.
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
    /// The last billed call among these transcript lines (the main transcript's tail is enough: Claude Code appends), or
    /// none: also when a compaction was written after it, since the conversation is small since then whatever that call
    /// sent (review of task c14566d4: a compaction whose resume then made no call, refused by the limit say, must not be
    /// compacted again at every retry, each pass summarising the summary).
    /// </summary>
    public static Maybe<UsageCall> LastCall(IReadOnlyList<string> lines) =>
        lines.Reverse()
            .Select(line => line.Contains("\"compact_boundary\"", StringComparison.Ordinal) ? (Boundary: true, Call: Maybe<UsageCall>.None) : (Boundary: false, Call: ClaudeUsage.CallOf(line)))
            .FirstOrDefault(seen => seen.Boundary || seen.Call.HasValue, (Boundary: false, Call: Maybe<UsageCall>.None))
            .Call;

    /// <summary>What to do before a resume: compact, or not and watch whether the "warm" guess was right, or neither.</summary>
    public enum Verdict { Leave, Compact, WatchWarm }

    /// <summary>
    /// The verdict for a resume at <paramref name="now"/> of a session whose transcript tail is <paramref name="lines"/>:
    /// <see cref="Verdict.Compact"/> when its last call was big, on a dear model and older than its cache's life
    /// (CacheLifeOf); <see cref="Verdict.WatchWarm"/> when big and dear but judged still warm, so the resume's first call
    /// is checked (WasCold); else <see cref="Verdict.Leave"/>.
    /// </summary>
    /// <param name="bigPrompt">The size that counts as big: BigPrompt for a task's session, ManagerCompaction.BigPrompt for
    /// the manager, whose kept part (system prompt and summary) is smaller, so compacting it pays from a smaller size.</param>
    public static Verdict VerdictOf(IReadOnlyList<string> lines, DateTimeOffset now, long bigPrompt = BigPrompt) =>
        LastCall(lines) is { HasValue: true } last && last.Value.Prompt >= bigPrompt && CheaperModelOnly(last.Value.Model)
            ? now - last.Value.At > CacheLifeOf(lines) ? Verdict.Compact : Verdict.WatchWarm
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
