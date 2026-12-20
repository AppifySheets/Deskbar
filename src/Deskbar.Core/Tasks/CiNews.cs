using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// CI NEWS FROM GITHUB'S WEBHOOK (Deskbar task 4c8b43d7). The relay at report.deskbar.app (relay/src/ci.js) receives the
// AppifySheets organisation webhook, checks its signature and sends every connected Deskbar a short summary of each
// FINISHED workflow run (or check suite of another CI app) in an organisation its user belongs to. CiNewsClient keeps
// that connection; this file is the message and its parsing, pure so the tests can feed it text.
//
// The news is a reason to LOOK, never a fact the watch records: RepoWatchPoll.Heard asks GitHub at once about the
// repository the news names, through the same lookups the minute poll uses, and every rule (red main, a failed check,
// a run that ended) runs on that look's answer. So a forged, duplicated or out-of-order message can at worst cause one
// extra look, and a missed one costs at most the minute until the next tick.

/// <summary>One finished run as the relay summarises it (relay/src/ci.js, compact).</summary>
/// <param name="Repository">"owner/repo".</param>
/// <param name="Kind">"run" for a GitHub Actions workflow run, "suite" for another CI app's check suite.</param>
/// <param name="Conclusion">GitHub's word for how it ended: success, failure, cancelled, timed_out, and so on.</param>
public sealed record CiNews(string Repository, string Kind, string Name, string Branch, string Sha, string Conclusion,
    string Url, IReadOnlyList<int> PullRequests)
{
    /// <summary>Whether the run ended red: GitHub's failure, timed_out or startup_failure.</summary>
    public bool Red => Conclusion is "failure" or "timed_out" or "startup_failure";

    /// <summary>
    /// The news in one relay message, or None for anything else the relay sends (its "hello" on connect, a "pong") and for
    /// text that is not JSON or lacks a repository. Never throws: a message that cannot be read is skipped, not fatal.
    /// </summary>
    public static Maybe<CiNews> Parse(string message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            if (!document.RootElement.TryGetProperty("news", out var news) || news.ValueKind != JsonValueKind.Object)
                return Maybe<CiNews>.None;
            var repository = Text(news, "repository");
            return repository.Contains('/')
                ? new CiNews(repository, Text(news, "kind"), Text(news, "name"), Text(news, "branch"), Text(news, "sha"),
                    Text(news, "conclusion"), Text(news, "url"), Numbers(news, "pullRequests"))
                : Maybe<CiNews>.None;
        }
        catch (JsonException)
        {
            return Maybe<CiNews>.None;
        }
    }

    /// <summary>Whether the message is the relay's greeting on connect: a top-level "hello" object.</summary>
    public static bool IsHello(string message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("hello", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // A string property, or "" when it is missing, null or not a string (the relay sends null for what GitHub left out).
    static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    static IReadOnlyList<int> Numbers(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out _)).Select(n => n.GetInt32())]
            : [];
}
