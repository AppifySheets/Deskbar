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

/// <summary>
/// What a click on the "Start a Deskbar task" button does (spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
/// "The button", steps 1 to 4): open the task that already holds the thread, or make one through the inbox's take path
/// (<see cref="TaskService.TakeClicked"/>). It never starts a session and never writes to GitHub: only Start, pressed in
/// Deskbar, may claim the thread and start Claude, and <see cref="TaskItem.Unclaimed"/> is what tells Start there is a claim
/// to make. The window is not this class's business: it answers the task's id and the caller opens it, as `task open` does.
/// </summary>
/// <param name="tasks">The board's service.</param>
/// <param name="read">gh's reading of one thread (GitHubCli.Thread).</param>
/// <param name="login">This PC's gh login if it is known by now (the read has learnt it); none counts as nobody's.</param>
/// <param name="place">Where a thread of a repository goes (InboxPlacement.Place over the app's workspaces).</param>
public sealed class TaskFromThread(TaskService tasks, Func<IssueLink, Task<Result<ThreadFacts>>> read, Func<Maybe<string>> login,
    Func<string, InboxPlace> place)
{
    /// <summary>The label that marks a thread as Claude's to take; the same one the inbox looks for.</summary>
    const string ClaudeLabel = "claude";

    /// <summary>The id of the task for the thread: the one that holds it, or a new one. A failed read is a failure and makes no task.</summary>
    public async Task<Result<Guid>> Open(IssueLink thread)
    {
        // Step 1: a task holding the thread as its own briefing or as picked up, on any status (a closed one too: it is the
        // task's history, and Deskbar does not make a second). An Author or Asked side does not count: those threads are
        // the task's own pull request or a question it put, not the work the thread asks for. The newest holder wins.
        var holder = tasks.Board.Tasks
            .Where(t => t.Issues.Any(i => i.Link.Key == thread.Key && i.Side is IssueSide.Briefing or IssueSide.Picked))
            .OrderByDescending(t => t.UpdatedAt)
            .FirstOrDefault();
        if (holder is not null) return Result.Success(holder.Id);

        // Step 2: read the thread. A failure names the thread and gh's first line, and no task is made.
        var facts = await read(thread);
        if (facts.IsFailure)
            return Result.Failure<Guid>($"Could not read {thread.Label}: {facts.Error.Split('\n')[0].Trim()}");
        var f = facts.Value;

        // Step 3: the take. A companion issue is placed by the code repository its body names (PlacementRepo), and is related
        // to the task its body names when that task is on this board.
        var related = TaskIssueBody.TaskIdOf(f.Body).Bind(id => tasks.Board.Tasks.Any(t => t.Id == id) ? Maybe.From(id) : Maybe<Guid>.None);
        var made = tasks.TakeClicked(
            new InboxThread(thread, f.Title, f.Body, f.Author, f.Association, DateTimeOffset.UtcNow, Intake: false),
            place(TaskIssueBody.PlacementRepo(thread, f.Body)), related, Unclaimed(thread, f));
        return made.Map(t => t.Id);
    }

    // Step 4: the thread was free for Claude to take: it has the label, and it is an issue with no assignees or one assigned
    // to this login. A pull request with no assignees is not free: the inbox never takes an unassigned pull request as
    // intake, so Start has nothing to claim on one. Assignees are lower case in the facts; the login is compared the same way.
    bool Unclaimed(IssueLink thread, ThreadFacts f) =>
        f.Labels.Contains(ClaudeLabel)
        && ((thread.Kind == IssueKind.Issue && f.Assignees.Count == 0)
            || login().Match(me => f.Assignees.Contains(me.ToLowerInvariant()), () => false));
}
