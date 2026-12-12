using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// What a GitHub issue or pull request says, as the Start a Deskbar task button needs it (spec
/// docs/superpowers/specs/2026-12-10-task-issue-design.md): the text, who wrote it, whether it is open, and its labels
/// and assignees (lower case, as GitHub compares logins and label names without case).
/// </summary>
public sealed record ThreadFacts(string Title, string Body, string Author, string Association, bool Open,
    IReadOnlyList<string> Labels, IReadOnlyList<string> Assignees)
{
    /// <summary>The jq that turns <c>repos/o/r/issues/n</c> into one JSON line of the fixed shape <see cref="Parse"/> reads.</summary>
    public const string Jq = "{title, body, author: .user.login, association: .author_association, state, labels: [.labels[].name], assignees: [.assignees[].login]}";

    /// <summary>gh's answer through <see cref="Jq"/> as facts; a failure for anything that does not read.</summary>
    public static Result<ThreadFacts> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var e = document.RootElement;
            var text = (string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var names = (string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? (IReadOnlyList<string>)v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!.ToLowerInvariant()).ToArray()
                : [];
            return Result.Success(new ThreadFacts(text("title"), text("body"), text("author"), text("association"), text("state") == "open",
                names("labels"), names("assignees")));
        }
        catch (JsonException e)
        {
            return Result.Failure<ThreadFacts>($"gh answered something unexpected for the thread: {e.Message}");
        }
    }
}
