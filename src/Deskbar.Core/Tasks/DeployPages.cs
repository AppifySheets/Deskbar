using System.Net;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tasks;

// READING A DEPLOY RECIPE'S PAGE (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md,
// "Reading a page" and "Handing it over"). A recipe names pages whose body holds the commit the deployed app runs: a
// version endpoint ("2026.11.29.14-f1dab20"), a health page's JSON with a `commit` field, a footer. This file reads one.
//
// THE COMMIT IN A BODY (CommitIn). The body is split on every character that is not a letter or a digit; the candidates
// are the tokens of 7 to 40 hex digits; the answer is the LAST candidate holding a letter a-f, or failing that the last
// candidate. Last, because a version page leads with the version and ends with the commit; holding a letter, because a
// date ("20261129") is all digits and a commit almost never is. Lower case, as GitHub's compare takes it either way.
//
// THE READ ITSELF (ReadAsync). One GET, 10 seconds at most, at most 4 KB of body read (a version page is a line; a page
// that sends a megabyte is not one, and its commit would be past where anybody looks), no cookies, and the User-Agent
// "Deskbar/<version>" as UpdateService sends it. A page that does not answer 2xx is a failure in the page's own words
// ("answered 404 Not Found"). Failures are Results, never exceptions: an unreachable page is expected, it is the reason a
// recipe gets dropped after an hour (DeployRecipes).
//
// WHO READS. Twice: the CLIENT reads every page before it hands a recipe over (Precheck, from the `ctl` process and the
// Store's console client), because the server runs requests on the UI thread and a slow page must not freeze the bar;
// and DeployRecipeWatch reads them every 5 minutes, off the UI thread.
public static class DeployPages
{
    /// <summary>How long one read may take.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>How much of a page's body is read at most.</summary>
    public const int MaxBytes = 4096;

    /// <summary>The commit the body holds (see the header), lower case, or none when no token can be one.</summary>
    public static Maybe<string> CommitIn(string body) =>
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
    /// The first <see cref="MaxBytes"/> of the page's body as text, or why the page could not be read: no answer, no answer
    /// within the timeout, or an answer that is not 2xx.
    /// </summary>
    public static async Task<Result<string>> ReadAsync(HttpClient http, string url, CancellationToken cancel = default)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!response.IsSuccessStatusCode)
                return Result.Failure<string>($"answered {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());
            await using var stream = await response.Content.ReadAsStreamAsync(cancel);
            var buffer = new byte[MaxBytes];
            var read = await Filled(stream, buffer, 0, cancel);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // HttpClient's own timeout surfaces as a cancellation nobody asked for (as in ReportClient).
            return Result.Failure<string>($"no answer within {Timeout.TotalSeconds:0} seconds");
        }
        catch (HttpRequestException e)
        {
            return Result.Failure<string>($"no answer: {e.Message}");
        }
        catch (InvalidOperationException e)
        {
            // A URL HttpClient will not request (a relative one slipped past the syntax check).
            return Result.Failure<string>($"cannot be requested: {e.Message}");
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
    // then, with the reason per URL, and nothing is sent to Deskbar. Any other command passes through untouched (None).

    /// <summary>
    /// None when <paramref name="args"/> is no `task deploy-check` or every page it names reports a commit; otherwise the
    /// refusal to print instead of sending the command (see above). <paramref name="read"/> reads one page's body.
    /// </summary>
    public static async Task<Maybe<ControlReply>> Precheck(IReadOnlyList<string> args, Func<string, Task<Result<string>>> read)
    {
        if (ControlArguments.DeployCheckUrls(args) is not { HasValue: true } urls) return Maybe<ControlReply>.None;
        // All at once: a recipe names a page or two, each bounded by the timeout, and a refusal lists every one that failed.
        var looks = await Task.WhenAll(urls.Value.Select(async url => (Url: url, Page: await CommitAt(url, read))));
        return looks.Where(l => l.Page.IsFailure).ToArray() is { Length: > 0 } failed
            ? Maybe.From(ControlReply.Fail(
                "Nothing was handed over to Deskbar; these pages cannot be read for a commit:\n"
                + string.Join("\n", failed.Select(f => $"- {f.Url}: {f.Page.Error}"))))
            : Maybe<ControlReply>.None;
    }
}

/// <summary>One page's answer: the URL, the commit its body holds (lower case) and the text around it the page showed.</summary>
public sealed record PageCommit(string Url, string Commit, string Shown);
