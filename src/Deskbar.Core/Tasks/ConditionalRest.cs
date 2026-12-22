using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// One REST answer remembered for its next look: the ETag GitHub sent with it and what gh printed for it (the output of
/// the jq the look asks with, not GitHub's raw JSON).
/// </summary>
public sealed record RestAnswer(string ETag, string Output);

// ASKS GITHUB'S REST API AGAIN ONLY FOR WHAT CHANGED (Deskbar task 80ee03b4, measured 2026-12-11). Everything signed in
// as Petre shares one REST budget of 5,000 calls an hour: the Claude sessions, this app, and the nightly deploy in
// gepha-geo/stock-deploy, which ran out of it two nights running. Sampled that morning, the budget went at 65 to 90
// calls a minute, and Deskbar was the parent of nearly every gh call: PullRequestWatch asks each pull request a waiting
// question links every half minute (26 of them on the board then, about 3,100 calls an hour on their own), and
// RunningChangeWatch asks the open ones again every minute. Nearly all of those answers were the same as the last.
//
// GitHub answers a request that carries the last answer's ETag in If-None-Match with 304 Not Modified when nothing
// changed, and a 304 does not count against the budget (GitHub's docs, "conditional requests"; measured: 40 such calls
// through gh moved `used` by 5, the background spend of the same 8 seconds). So the look keeps each answer with its ETag
// and sends the ETag next time: an unchanged pull request costs nothing, and a merge still shows within the same half
// minute, because a merge changes the answer and GitHub sends it in full.
//
// HOW GH CARRIES IT (measured with gh 2.x): `gh api --include` prints the status line and headers, a blank line, then the
// body (or the --jq output). A 304 has no body, and gh exits 1 on it ("gh: HTTP 304" without --jq, "unexpected end of
// JSON input" with one), so ClaudeCli hands it over as a failure whose text still carries the status line. Read below
// takes "HTTP/... 304" at the start of a line in that text to mean "the remembered answer stands". The header lines end
// in CRLF and the status line in LF, so the text is split after normalising line ends.
public static class ConditionalRest
{
    /// <summary>
    /// The arguments of <c>gh api</c> for one REST path read through <paramref name="jq"/>: with <c>--include</c>, so the
    /// answer's ETag can be kept, and with the last answer's ETag in If-None-Match when there is one.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string path, string jq, Maybe<RestAnswer> last) =>
        ["api", "--include", .. last.HasValue ? new[] { "-H", $"If-None-Match: {last.Value.ETag}" } : [], path, "--jq", jq];

    /// <summary>
    /// What a run of <see cref="Arguments"/> answered: the output to read, and the answer to send next time (none when
    /// GitHub sent no ETag, so the next look asks in full). A 304 hands back <paramref name="last"/> unchanged. Any other
    /// failure stays a failure; a 304 with nothing remembered cannot come from Arguments and is a failure too.
    /// </summary>
    public static Result<(string Output, Maybe<RestAnswer> Remember)> Read(Result<string> run, Maybe<RestAnswer> last) =>
        run.IsSuccess
            ? Answered(run.Value)
            : NotModified.IsMatch(run.Error) && last.HasValue
                ? Result.Success((last.Value.Output, Maybe.From(last.Value)))
                : Result.Failure<(string, Maybe<RestAnswer>)>(WithoutHeaders(run.Error));

    // A failure's text without the response headers `--include` adds (Date, request id, rate-limit counters and twenty
    // more), so the watches' "could not look at" trace lines read as they did before: the status line stays, then GitHub's
    // message and gh's own. Line ends are normalised first, as for a 200.
    static string WithoutHeaders(string error) =>
        HeaderBlock.Replace(error.Replace("\r\n", "\n"), "$1");

    // The status line (kept, group 1), then the header lines and the blank line that ends them. gh prints header names
    // canonicalised ("Etag", "X-Ratelimit-Used"), so a header line starts with a capital; gh's own "gh: ..." line on
    // stderr starts lower-case and stays, and so does a JSON body, which starts with "{".
    static readonly Regex HeaderBlock = new(@"(^HTTP/\S+ \d{3}[^\n]*\n)(?:[A-Z][\w-]*:[^\n]*\n)*\n?", RegexOptions.Multiline);

    // A 200: the headers up to the first blank line, the output after it. Without a blank line gh printed no headers,
    // which `--include` always asks for, so that is not the answer this expects.
    static Result<(string Output, Maybe<RestAnswer> Remember)> Answered(string printed)
    {
        var text = printed.Replace("\r\n", "\n");
        // An answer the --jq made nothing of (a repository with no workflow runs) is headers alone, and ClaudeCli trims the
        // blank line that ended them.
        if (HeadersAlone.IsMatch(text)) text = text.TrimEnd() + "\n\n";
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0) return Result.Failure<(string, Maybe<RestAnswer>)>($"gh api --include printed no headers: {printed}");
        var output = text[(split + 2)..].Trim();
        var etag = ETag.Match(text[..split]);
        return Result.Success((output, etag.Success ? Maybe.From(new RestAnswer(etag.Groups[1].Value.Trim(), output)) : Maybe<RestAnswer>.None));
    }

    static readonly Regex HeadersAlone = new(@"\AHTTP/\S+ \d{3}[^\n]*(?:\n[A-Z][\w-]*:[^\n]*)*\s*\z");

    // "HTTP/2.0 304 Not Modified" (or HTTP/1.1) at the start of a line of the failure text.
    static readonly Regex NotModified = new(@"^HTTP/\S+ 304\b", RegexOptions.Multiline);

    // The ETag header, any case (gh prints "Etag"); weak ETags (W/"...") are sent back as they came.
    static readonly Regex ETag = new(@"^etag:[ \t]*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
}
