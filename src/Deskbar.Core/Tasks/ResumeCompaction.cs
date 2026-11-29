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
// THE RULE (Wanted): the session's last call, read from its transcript, is
//   * cold: more than CacheLife (an hour, the 1-hour cache Claude Code writes) ago,
//   * big:  its whole prompt at least BigPrompt tokens,
//   * on a model whose input costs at least twice CompactModel's (Opus and Fable today).
// A transcript with no billed call in its tail is not compacted: nothing says it is big.
//
// THE CALLER (ClaudeSessions.Wake) runs it inside the keeper's one queue slot, after the `claude stop` of a restart and
// before the resume, so the cap on running sessions still holds and two runs of claude never touch one session at once.
// A compaction that fails or times out changes nothing: the resume goes as it always did.
public static class ResumeCompaction
{
    /// <summary>The smallest prompt, in tokens, of a session's last call that makes it worth compacting (see the arithmetic).</summary>
    public const long BigPrompt = 150_000;

    /// <summary>How long Claude Code's prompt cache lives: a session idle longer resends its whole conversation.</summary>
    public static readonly TimeSpan CacheLife = TimeSpan.FromHours(1);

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

    /// <summary>Whether a session whose last call was <paramref name="last"/> is compacted before a resume at <paramref name="now"/>.</summary>
    public static bool Wanted(Maybe<UsageCall> last, DateTimeOffset now) =>
        last.Map(call => now - call.At > CacheLife && call.Prompt >= BigPrompt && CheaperModelOnly(call.Model))
            .GetValueOrDefault(false);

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

    static string Thousands(long tokens) => $"{Math.Round(tokens / 1000.0):0}K";
}
