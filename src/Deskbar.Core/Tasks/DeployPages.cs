using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tasks;

// READING A DEPLOY RECIPE'S PAGE (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md,
// "Reading a page" and "Handing it over"). A recipe names pages whose body holds the commit the deployed app runs: a
// version endpoint ("2026.11.29.14-f1dab20"), a health page's JSON with a `commit` field, a footer. This file reads one.
//
// THE COMMIT IN A BODY (CommitIn). First, a hex run the body LABELS as the commit: one right after a key named commit,
// sha, revision, rev or gitCommit (any case, as JSON `"commit": "..."`, `commit=...` or `commit: ...`); the last such one
// wins. A labelled value is the page saying which token is the commit, so it beats any guess (review of the first build:
// a health page with a build id and a commit gave the build id). Failing that, the guess: the body is split on every
// character that is not a letter or a digit; the candidates are the tokens of 7 to 40 hex digits; the answer is the LAST
// candidate holding a letter a-f, or failing that the last candidate. Last, because a version page leads with the version
// and ends with the commit; holding a letter, because a date ("20261129") is all digits and a commit almost never is.
// Lower case, as GitHub's compare takes it either way.
//
// THE READ ITSELF (ReadAsync). One GET, 10 seconds at most FOR THE WHOLE READ, headers and body alike, at most 4 KB of
// body read (a version page is a line; a page that sends a megabyte is not one, and its commit would be past where anybody
// looks), no cookies, and the User-Agent "Deskbar/<version>" as UpdateService sends it. The 10 seconds are a token of
// their own (review finding): with ResponseHeadersRead, HttpClient.Timeout stops at the headers, and a page that sent its
// headers and then stalled hung the watch for good. A page that does not answer 2xx is a failure in the page's own words
// ("answered 404 Not Found"). Every failure is a Result, never an exception, whatever the read throws (a connection reset
// mid-body is an IOException, not an HttpRequestException): an unreachable page is expected, it is the reason a recipe
// gets dropped after an hour (DeployRecipes).
//
// WHO READS. Twice: the CLIENT reads every page before it hands a recipe over (Checked, from the `ctl` process and the
// Store's console client), because the server runs requests on the UI thread and a slow page must not freeze the bar;
// and DeployRecipeWatch reads them every 5 minutes, off the UI thread.
public static class DeployPages
{
    /// <summary>How long one read may take, headers and body together.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>How much of a page's body is read at most.</summary>
    public const int MaxBytes = 4096;

    // A hex run right after a key that names a commit (see the header). The key stands alone (no letter or digit before
    // it, none between it and the separator), the value is 7 to 40 hex digits with no letter or digit after it.
    static readonly Regex Labelled = new(
        """(?<![A-Za-z0-9])(?:git[_-]?commit|commit|sha|revision|rev)["']?\s*[:=]\s*["']?([0-9A-Fa-f]{7,40})(?![A-Za-z0-9])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The commit the body holds (see the header), lower case, or none when no token can be one.</summary>
    public static Maybe<string> CommitIn(string body) =>
        Labelled.Matches(body).Select(m => m.Groups[1].Value).LastOrDefault() is { } labelled
            ? labelled.ToLowerInvariant()
            : Guessed(body);

    // The guess when nothing is labelled (see the header).
    static Maybe<string> Guessed(string body) =>
        Tokens(body)
            .Where(t => t.Length is >= 7 and <= 40 && t.All(Uri.IsHexDigit))
            .ToArray() is { Length: > 0 } candidates
            ? (candidates.LastOrDefault(c => c.Any(char.IsLetter)) ?? candidates[^1]).ToLowerInvariant()
            : Maybe<string>.None;

    // The body's runs of letters and digits, in order.
    static IEnumerable<string> Tokens(string body) =>
        body.Split(body.Where(c => !char.IsLetterOrDigit(c)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// What the page showed around the commit, for the evidence line: the run of characters holding the commit's last
    /// occurrence, up to whitespace or a quote, bracket or separator ("2026.11.29.14-f1dab20" from a version page,
    /// "f1dab20" alone from a JSON field). At most 80 characters; the commit itself when it is not found as written.
    /// </summary>
    public static string ShownAround(string body, string commit)
    {
        var at = body.LastIndexOf(commit, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return commit;
        var start = Enumerable.Range(0, at).Reverse().TakeWhile(i => !Stops(body[i])).DefaultIfEmpty(at).Min();
        var end = Enumerable.Range(at, body.Length - at).TakeWhile(i => !Stops(body[i])).DefaultIfEmpty(at).Max() + 1;
        var shown = body[start..end];
        return shown.Length <= 80 ? shown : body.Substring(at, commit.Length);
    }

    // Where the shown run stops: whitespace and the characters that frame a value in JSON or HTML.
    static bool Stops(char c) => char.IsWhiteSpace(c) || "\"'`,;:{}[]()<>=".Contains(c);

    /// <summary>
    /// The HttpClient pages are read with: no cookies, the 10 second timeout, and "Deskbar/&lt;version&gt;" as its
    /// User-Agent (UpdateService's form). One per process; HttpClient is meant to be shared.
    /// </summary>
    public static HttpClient NewClient(string version)
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { Timeout = Timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"Deskbar/{version}");
        return client;
    }

    /// <summary>
    /// The first <see cref="MaxBytes"/> of the page's body as text, or why the page could not be read: no answer, no whole
    /// answer within <paramref name="timeout"/> (<see cref="Timeout"/> unless a test gives a shorter one), an answer that
    /// is not 2xx, or anything else the read threw.
    /// </summary>
    public static async Task<Result<string>> ReadAsync(HttpClient http, string url, CancellationToken cancel = default, TimeSpan? timeout = null)
    {
        var limit = timeout ?? Timeout;
        // The whole read, headers and body, runs under this one token (see the header).
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(limit);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                return Result.Failure<string>($"answered {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[MaxBytes];
            var read = await Filled(stream, buffer, 0, deadline.Token);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // Our deadline, or HttpClient's own timeout, surfaces as a cancellation nobody asked for (as in ReportClient).
            return Result.Failure<string>($"no answer within {limit.TotalSeconds:0.#} seconds");
        }
        catch (HttpRequestException e)
        {
            return Result.Failure<string>($"no answer: {e.Message}");
        }
        catch (Exception e)
        {
            // Anything else the read threw (a connection reset mid-body, a URL HttpClient will not request): a failure of
            // this page, never an exception that would stop the watch or the client.
            return Result.Failure<string>($"could not be read: {e.Message}");
        }
    }

    // Reads into the buffer until it is full or the body ends; a stream hands over what has arrived, not all at once.
    static async Task<int> Filled(Stream stream, byte[] buffer, int sofar, CancellationToken cancel)
    {
        var read = sofar == buffer.Length ? 0 : await stream.ReadAsync(buffer.AsMemory(sofar), cancel);
        return read == 0 ? sofar : await Filled(stream, buffer, sofar + read, cancel);
    }

    /// <summary>
    /// The commit one page reports: the page read by <paramref name="read"/>, then <see cref="CommitIn"/>, with the
    /// failure saying which of the two went wrong.
    /// </summary>
    public static async Task<Result<PageCommit>> CommitAt(string url, Func<string, Task<Result<string>>> read) =>
        (await read(url)).Bind(body => CommitIn(body)
            .ToResult("holds no commit (no run of 7 to 40 hex digits)")
            .Map(commit => new PageCommit(url, commit, ShownAround(body, commit))));

    // THE CLIENT'S CHECK BEFORE A RECIPE IS HANDED OVER (spec, "Handing it over"). A `task deploy-check` reads every page
    // here, in the client process, and a page that does not answer 2xx or holds no commit refuses the command there and
    // then, with the reason per URL, and nothing is sent to Deskbar. When every page reads, the command is sent, and the
    // reply gets `deployCheckRead`, the commit read from each page and the text around it (WithReads), so the session sees
    // which token Deskbar took and can tell when it took the wrong one. Any other command is just sent.

    /// <summary>
    /// The reply to <paramref name="args"/>: <paramref name="send"/>'s, unless it is a `task deploy-check` whose pages do
    /// not all read for a commit, which is refused without sending (see above). <paramref name="read"/> reads one page.
    /// </summary>
    public static async Task<ControlReply> Checked(IReadOnlyList<string> args, Func<string, Task<Result<string>>> read,
        Func<Task<ControlReply>> send)
    {
        if (ControlArguments.DeployCheckUrls(args) is not { HasValue: true } urls) return await send();
        // All at once: a recipe names a page or two, each bounded by the timeout, and a refusal lists every one that failed.
        var looks = await Task.WhenAll(urls.Value.Select(async url => (Url: url, Page: await CommitAt(url, read))));
        return looks.Where(l => l.Page.IsFailure).ToArray() is { Length: > 0 } failed
            ? ControlReply.Fail(
                "Nothing was handed over to Deskbar; these pages cannot be read for a commit:\n"
                + string.Join("\n", failed.Select(f => $"- {f.Url}: {f.Page.Error}")))
            : WithReads(await send(), looks.Select(l => l.Page.Value).ToArray());
    }

    /// <summary>
    /// The reply with `deployCheckRead`, [{url, commit, shown}] per page, added to its JSON object; any reply that is not
    /// a success with a JSON object (a refusal, Deskbar not running) comes back as it is.
    /// </summary>
    public static ControlReply WithReads(ControlReply reply, IReadOnlyList<PageCommit> reads)
    {
        if (reply.ExitCode != ControlReply.Ok) return reply;
        try
        {
            if (JsonNode.Parse(reply.Output) is not JsonObject json) return reply;
            json["deployCheckRead"] = new JsonArray(reads
                .Select(r => (JsonNode)new JsonObject { ["url"] = r.Url, ["commit"] = r.Commit, ["shown"] = r.Shown })
                .ToArray());
            return reply with { Output = json.ToJsonString(Indented) };
        }
        catch (JsonException)
        {
            return reply;
        }
    }

    static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

/// <summary>One page's answer: the URL, the commit its body holds (lower case) and the text around it the page showed.</summary>
public sealed record PageCommit(string Url, string Commit, string Shown);
