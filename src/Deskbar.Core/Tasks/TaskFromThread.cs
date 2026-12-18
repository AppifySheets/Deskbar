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
    /// <summary>The label that marks a thread as Claude's to take; the same one the inbox looks for.</summary>
    const string ClaudeLabel = "claude";

    /// <summary>
    /// Whether the thread is the inbox's to give (spec "The button", step 4): it is open, has the `claude` label, and either it is an
    /// issue nobody is assigned to (<see cref="IsIntake"/>), or <paramref name="login"/> is among its assignees.
    /// </summary>
    // One rule for both ends of a click-made task, so they cannot drift: the click marks the task Unclaimed with it
    // (TaskFromThread), and Start's claim reads the thread again with it (ClaudeInbox.ClaimForStart), since the thread may
    // have moved between the click and the press. A thread assigned to this login is free for it however many others it is
    // assigned to (Deskbar task 443a40f4: every assignee's inbox takes such a thread, since another login's claim counts only
    // on an intake issue, InboxRules.EarliestClaim), so Start claims it as the inbox would. A thread assigned only to others
    // is theirs. A pull request with no assignees is not free: the inbox never takes an unassigned pull request as intake.
    // Assignees are lower case in the facts; the login is compared the same way.
    // Final review of PR 2, M4: a closed thread is nobody's to take (the inbox lists open threads only), so it is never
    // free, and a click on it never marks its task Unclaimed.
    public bool FreeForClaude(IssueLink thread, Maybe<string> login) =>
        Open
        && Labels.Contains(ClaudeLabel)
        && (IsIntake(thread) || login.Match(me => Assignees.Contains(me.ToLowerInvariant()), () => false));

    /// <summary>
    /// Whether the thread reads as a team intake issue: an issue with no assignee, which a claim assigns this login to first
    /// (as the inbox's intake take does), where a thread already assigned to this login is only posted on.
    /// </summary>
    public bool IsIntake(IssueLink thread) => thread.Kind == IssueKind.Issue && Assignees.Count == 0;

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
/// <param name="place">Where a thread goes, by its repositories in the order to try them (InboxPlacement.Place over the app's workspaces).</param>
/// <param name="names">People's GitHub profile names (Deskbar task a9ade916): the author's is learnt before the take, so the
/// description names them by name; without it they show by login.</param>
public sealed class TaskFromThread(TaskService tasks, Func<IssueLink, Task<Result<ThreadFacts>>> read, Func<Maybe<string>> login,
    Func<IReadOnlyList<string>, InboxPlace> place, PersonNames? names = null)
{
    // Clicks whose read is still out, by thread key. A second click on the same thread (a double-click in the browser, the
    // link followed twice) awaits the first one's answer instead of starting its own, so one thread never yields two tasks.
    // Touched only on the UI thread (control commands and their continuations run there), so a plain dictionary is enough.
    readonly Dictionary<string, Task<Result<Guid>>> inFlight = [];

    // A task holding the thread as its own briefing, as picked up, or as its own pull request (Author), on any status (a
    // closed one too: it is the task's history, and Deskbar does not make a second). Final review of PR 2, I2: the owner
    // clicking the button atop their own pull request opens the task that made it, rather than a second task asking that
    // task. An Asked side still does not count: that thread is a question the task put on someone else's work, not the
    // work itself, so a click on it makes the task the thread asks for. The newest holder wins.
    Maybe<Guid> Holder(IssueLink thread) =>
        tasks.Board.Tasks
            .Where(t => t.Issues.Any(i => i.Link.Key == thread.Key && i.Side is IssueSide.Briefing or IssueSide.Picked or IssueSide.Author))
            .OrderByDescending(t => t.UpdatedAt)
            .Select(t => Maybe.From(t.Id))
            .FirstOrDefault();

    /// <summary>The id of the task for the thread: the one that holds it, or a new one. A failed read is a failure and makes no task.</summary>
    public Task<Result<Guid>> Open(IssueLink thread)
    {
        // Step 1: the holder, with nothing read.
        if (Holder(thread) is { HasValue: true } holder) return Task.FromResult(Result.Success(holder.Value));
        // A click already out for this thread: share its answer.
        if (inFlight.TryGetValue(thread.Key, out var running)) return running;
        var started = MakeThenForget(thread);
        // A read that answered at once is already finished and forgotten; only one still out is kept for a second click.
        if (!started.IsCompleted) inFlight[thread.Key] = started;
        return started;
    }

    // Make, and drop the in-flight entry when it ends, whatever way (the finally runs on the caller's context, the UI thread).
    async Task<Result<Guid>> MakeThenForget(IssueLink thread)
    {
        try
        {
            return await Make(thread);
        }
        finally
        {
            inFlight.Remove(thread.Key);
        }
    }

    async Task<Result<Guid>> Make(IssueLink thread)
    {
        // Step 2: read the thread. A failure names the thread and gh's first line, and no task is made.
        var facts = await read(thread);
        if (facts.IsFailure)
            return Result.Failure<Guid>($"Could not read {thread.Label}: {facts.Error.Split('\n')[0].Trim()}");
        var f = facts.Value;

        // The author's name for the description's heading (Deskbar task a9ade916). Learn never fails: a failed call leaves
        // the author shown by login. It runs before the holder check below, which must stay the last thing before the take.
        if (names is not null) await names.Learn([f.Author]);

        // The read took a moment: the inbox may have taken the thread meanwhile. The holder is looked up again right before
        // the take; both run on the UI thread, so nothing can slip in between this check and TakeClicked.
        if (Holder(thread) is { HasValue: true } taken) return Result.Success(taken.Value);

        // Step 3: the take. A companion issue is placed by the code repository its body names (PlacementRepo). The task the
        // body comes from (its companion marker, or the first task link atop it) is related when it is on this board, and
        // otherwise lends the new task its id (Deskbar task 5af45e5c): it is the colleague's task on their PC, and the same
        // id makes the link in the thread open this PC's task too.
        var related = TaskIssueBody.RelatedOnBoard(f.Body, tasks.Board);
        var shared = TaskIssueBody.SharedIdFor(f.Body, tasks.Board);
        // Deskbar task 6fa3e0a8: a thread free for Claude is one the inbox would have taken, so the take marks it as the
        // inbox does (TaskService.TakeClicked's comment), Reviews included: another login's pull request is handed over for
        // review. With no login known, no pull request is free (FreeForClaude: only an intake issue is), and Reviews is false.
        var asThread = new InboxThread(thread, f.Title, f.Body, f.Author, f.Association, tasks.CurrentTime(), Intake: false);
        var reviews = login().Match(me => InboxRules.Reviews(asThread, me), () => false);
        return tasks.TakeClicked(asThread, place(TaskIssueBody.PlacementRepos(thread, f.Body)), related, Unclaimed(thread, f),
                names is null ? null : names.Of, reviews, shared, login())
            .Map(t => t.Id);
    }

    // Step 4: the thread was free for Claude to take (ThreadFacts.FreeForClaude, the rule Start's claim reads it with again).
    bool Unclaimed(IssueLink thread, ThreadFacts f) => f.FreeForClaude(thread, login());
}
