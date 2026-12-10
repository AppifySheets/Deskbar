using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// ISSUES ON TASKS, WATCHED LIKE PULL REQUESTS (Deskbar task 4c1efc97; design
// docs/superpowers/specs/2026-12-02-shared-tasks-github-design.md, "Issues on tasks").
//
// A business user's Claude files a task for the team as a GitHub issue; an executor's Claude picks it up and works on it.
// The two Claudes talk on the issue, each for its own person ("our claudes are our avatars on the issue", the user,
// 2026-12-02). Before this, each side ran a polling loop of its own while it waited for the other. Now the issue sits on
// each side's task, the way the task's pull requests do, and Deskbar asks GitHub about it every minute (IssueWatchPoll):
// a new comment from the OTHER side lands on the task as a Deskbar line and wakes the task's session with it, and the
// issue closing does the same once.
//
// WHICH SIDE A TASK IS ON comes from how the issue got there. The task's own session filed it (`gh issue create`, seen by
// the PostToolUse hook): this side filed it, the business side. Added by hand (`task issue <url>`, the executor's
// pick-up): this side picked it up. That matters because both sides may post as the same GitHub login (the user tests
// the flow with two of his own sessions, and one person can hold both roles), so the login alone cannot tell them apart.
// Each side's Claude starts its comments with a marker line, invisible on GitHub (the briefs repository's CLAUDE.md and
// the pick-up's instructions say so): a comment carrying the other side's marker is the other side's; one with no
// marker counts when another login wrote it (a person commenting on GitHub). The task's own side never wakes it.
//
// Nothing here runs a process: GitHubCli asks gh, IssueWatchPoll decides when, TaskService keeps the memory. These are
// the pure rules, tested without GitHub.
public static class TaskIssues
{
    /// <summary>The marker line the business side's Claude starts every issue comment with.</summary>
    public const string BusinessMarker = "<!-- deskbar:business -->";

    /// <summary>The marker line the executor side's Claude starts every issue comment with.</summary>
    public const string ExecutorMarker = "<!-- deskbar:executor -->";

    // PR COMMENT WATCH (docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "Rules"): a pull request has two
    // sides of its own. The author side is the session whose own pull request it is (or one handed over to it); the asker
    // side is a session that asked a question on it. Both may post as one GitHub login (two of one person's sessions), so
    // each starts its comments with its marker, as the issue sides do; the watch's nudge tells each which one to use.

    /// <summary>The marker line a pull request's own session (its author, or the one it was handed to) starts comments with.</summary>
    public const string AuthorMarker = "<!-- deskbar:author -->";

    /// <summary>The marker line a session that asked a question on a pull request starts its comments with.</summary>
    public const string AskerMarker = "<!-- deskbar:asker -->";

    const string MarkerStart = "<!-- deskbar:";

    // A GitHub issue link anywhere in a text. Only /issues/<n>: a pull request's /pull/<n> is AskedPullRequests' business.
    static readonly Regex Link = new(@"https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/issues/(?<number>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // `gh issue create` as a command of its own anywhere in the line, the same rule as TaskPullRequests' CreateCommand.
    static readonly Regex CreateCommand = new(@"(^|[;&|(){}\n]\s*)gh\s+issue\s+create\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A GitHub issue OR pull request link anywhere in a text (PR comment watch). GitHub numbers issues and pull requests from
    // one sequence, so the number alone names the thread; the kind only decides which URL form is written back.
    static readonly Regex ThreadLink = new(@"https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/(?<kind>issues|pull)/(?<number>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Every GitHub issue or pull request link in a text, in order, each once, with its kind. A link into a thread's
    /// comment (`.../pull/7#issuecomment-1`) is its thread. Unlike <see cref="In"/>, which stays issues-only because the
    /// `gh issue create` hook relies on it, this is what the watch reads a stored entry or a task's own link through.
    /// </summary>
    public static IReadOnlyList<IssueLink> Thread(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : ThreadLink.Matches(text)
                .Select(m => int.TryParse(m.Groups["number"].Value, out var n) && n > 0
                    ? new IssueLink(m.Groups["owner"].Value, m.Groups["repo"].Value, n,
                        m.Groups["kind"].Value.Equals("pull", StringComparison.OrdinalIgnoreCase) ? IssueKind.PullRequest : IssueKind.Issue)
                    : null)
                .Where(link => link is not null)
                .Select(link => link!)
                .DistinctBy(link => link.Key)
                .ToArray();

    /// <summary>Every GitHub issue link in a text, in order, each once.</summary>
    public static IReadOnlyList<IssueLink> In(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : Link.Matches(text)
                .Select(m => int.TryParse(m.Groups["number"].Value, out var n) && n > 0
                    ? new IssueLink(m.Groups["owner"].Value, m.Groups["repo"].Value, n)
                    : null)
                .Where(link => link is not null)
                .Select(link => link!)
                .DistinctBy(link => link.Key)
                .ToArray();

    /// <summary>
    /// The issues a session's command filed: the issue links in the tool's output when the command runs `gh issue create`
    /// (which prints the new issue's link), none otherwise.
    /// </summary>
    public static IReadOnlyList<IssueLink> Created(Maybe<string> command, string output) =>
        command.HasValue && CreateCommand.IsMatch(command.Value) ? In(output) : [];

    // `gh pr comment` as a command of its own anywhere in the line (PR comment watch, spec "The flow" step 3), the same rule
    // as CreateCommand: `echo gh pr comment` or a word inside another command's argument is no comment.
    static readonly Regex CommentCommand = new(@"(^|[;&|(){}\n]\s*)gh\s+pr\s+comment\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The link `gh pr comment` prints for the comment it wrote: a pull request link followed by #issuecomment-<id>.
    // Review fix 1: only this form counts. A bare /pull/N in the same output is another command's (a compound line's
    // `gh pr view 9` prints a url: line, `gh pr list --json url` prints many), and recording it as asked would wake the
    // session, or start one, on comments on pull requests it never asked about.
    static readonly Regex CommentLink = new(@"https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/pull/(?<number>\d+)#issuecomment-\d+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The pull requests a session's command commented on: when the command runs `gh pr comment`, the pull requests of
    /// the comment links in the tool's output (<c>.../pull/N#issuecomment-M</c>, what gh prints), each once, kind
    /// PullRequest; none otherwise. A bare pull request link or an issue's comment link is left out.
    /// </summary>
    public static IReadOnlyList<IssueLink> Commented(Maybe<string> command, string output) =>
        command.HasValue && CommentCommand.IsMatch(command.Value)
            ? CommentLink.Matches(output)
                .Select(m => int.TryParse(m.Groups["number"].Value, out var n) && n > 0
                    ? new IssueLink(m.Groups["owner"].Value, m.Groups["repo"].Value, n, IssueKind.PullRequest)
                    : null)
                .Where(link => link is not null)
                .Select(link => link!)
                .DistinctBy(link => link.Key)
                .ToArray()
            : [];

    /// <summary>
    /// The marker this task's own side writes on a thread of the given kind. A pull request the Claude inbox took is on its
    /// task as Picked, and there the session answers for the pull request's side, so it writes the AUTHOR marker (spec
    /// "Rules", "Which side a comment is on"); its other side is the asker. A picked-up issue keeps the executor marker.
    /// </summary>
    public static string OwnMarker(IssueSide side, IssueKind kind = IssueKind.Issue) =>
        side switch
        {
            IssueSide.Filed => BusinessMarker,
            IssueSide.Picked => kind == IssueKind.PullRequest ? AuthorMarker : ExecutorMarker,
            IssueSide.Author => AuthorMarker,
            IssueSide.Asked => AskerMarker,
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "a side every thread is on"),
        };

    /// <summary>
    /// Whether a comment is the other side's: it carries a Deskbar marker that is not this side's, or it carries none and
    /// a login other than this machine's own GitHub login wrote it. A claim comment (<see cref="InboxRules.ClaimOf"/>) is
    /// never the other side: it says which PC took the thread, it answers nothing (<see cref="IssueStep.Claims"/>).
    /// </summary>
    public static bool FromOtherSide(IssueComment comment, IssueSide side, string me, IssueKind kind = IssueKind.Issue) =>
        // An untrusted comment (a stranger's or a bot's) is checked before anything else: no marker vouches for it.
        Trusted(comment) && InboxRules.ClaimOf(comment.Body).HasNoValue &&
        (comment.Body.TrimStart().StartsWith(MarkerStart, StringComparison.Ordinal)
            ? !comment.Body.TrimStart().StartsWith(OwnMarker(side, kind), StringComparison.Ordinal)
            : !string.Equals(comment.Login, me, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a comment may wake a session at all. Anyone can comment on a public repository, and what a comment says
    /// reaches a session that acts on it, so only the repository's own people count: author_association OWNER, MEMBER or
    /// COLLABORATOR. A bot never counts (GitHub's user type Bot, or a login ending "[bot]"), whatever its association.
    /// </summary>
    public static bool Trusted(IssueComment comment) =>
        !comment.Bot
        && !comment.Login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
        && comment.Association.ToUpperInvariant() is "OWNER" or "MEMBER" or "COLLABORATOR";

    /// <summary>
    /// One look at an issue against what the task remembers: the issue as it is to be remembered now, the other side's new
    /// comments (oldest first) and, when the issue closed since the last look, why. An issue never looked at before
    /// (<see cref="TaskIssue.LastComment"/> null, as a picked-up issue starts) only learns where its comments stand: what
    /// was said before the pick-up is in the task's description already, and must not wake anyone.
    /// </summary>
    //
    // Review finding 2: a picked-up issue remembers WHEN it was picked up (TaskIssue.Since), and its first look counts the
    // other side's comments written after that moment, so an answer that lands before the first look (up to a minute,
    // longer while gh fails) is told, not swallowed. One from before this existed (no Since) still only seeds.
    // Review finding 3: an issue closed before and open now was REOPENED, told once like a close.
    // PR comment watch: a task's OWN pull request (side Author) is told neither its close nor a reopen: RepoWatch already
    // reports the merge to that task, and a second line about the same merge would be noise. Its Closed is still
    // remembered like any thread's; the poll keeps a closed one on its list while the task is not Done, so comments
    // after a reopen are heard (IssueWatchPoll). An ASKED pull request is told once when it closes, and the
    // step says whether that close was a merge (IssueFacts.Merged), so the line and the nudge can say "was merged".
    // Ruling 5 (PR comment watch): an ASKED thread's FIRST look (no LastComment yet) adopts its closed state silently. A
    // session may ask on a pull request that merged already ("why did you do it this way?"), and that first look must not
    // start or wake a session just to say it merged: the asker knew. Only the other side's comments written after the
    // ask (Since) are told; a close or a reopen after that first look is told as usual.
    //
    // Claude inbox (part 2, spec "The flow" step 6): the PC that takes a thread posts a claim comment on it, and on the
    // ASKING task (Filed or Asked) that claim becomes one line, "Taken on GitHub: ...", so the person sees whose Claude
    // took their question; it never wakes the session (the step's Claims, not its NewComments, so Tells stays false). A
    // receiving task (Picked or Author) hears no claims: the claim on its thread is its own PC's, or a losing PC's that is
    // about to be deleted, and neither is news to it. Claims count in the same window as comments (after LastComment, or
    // after Since on a first look) and only from trusted commenters, as everything the watch tells.
    public static IssueStep Step(TaskIssue issue, IssueFacts facts, string me)
    {
        var newest = facts.Comments.Count == 0 ? issue.LastComment ?? 0 : Math.Max(facts.Comments.Max(c => c.Id), issue.LastComment ?? 0);
        var window = issue.LastComment is { } last
            ? facts.Comments.Where(c => c.Id > last).OrderBy(c => c.Id).ToArray()
            : issue.Since is { } since
                ? facts.Comments.Where(c => c.Created > since).OrderBy(c => c.Id).ToArray()
                : [];
        var fresh = window.Where(c => FromOtherSide(c, issue.Side, me, issue.Link.Kind)).ToArray();
        var claims = issue.Side is IssueSide.Filed or IssueSide.Asked
            ? window.Where(c => Trusted(c) && InboxRules.ClaimOf(c.Body).HasValue).ToArray()
            : [];
        var tellsState = issue.Side != IssueSide.Author && !(issue.Side == IssueSide.Asked && issue.LastComment is null);
        var closed = tellsState && facts.Closed && !issue.Closed ? Maybe.From(facts.StateReason) : Maybe<string>.None;
        var reopened = tellsState && !facts.Closed && issue.Closed;
        return new IssueStep(issue with { LastComment = newest, Closed = facts.Closed }, fresh, closed)
        {
            Reopened = reopened,
            Merged = closed.HasValue && facts.Merged,
            Claims = claims,
        };
    }

    /// <summary>A comment's text as Deskbar shows and sends it: the marker line, if any, taken off.</summary>
    public static string Text(IssueComment comment) =>
        comment.Body.TrimStart().StartsWith(MarkerStart, StringComparison.Ordinal)
            ? comment.Body.TrimStart() is var body && body.IndexOf("-->", StringComparison.Ordinal) is var end and >= 0
                ? body[(end + 3)..].Trim()
                : comment.Body.Trim()
            : comment.Body.Trim();

    /// <summary>The thread line a new comment becomes on the task, so the person reads it in Deskbar.</summary>
    public static string Note(IssueLink link, IssueComment comment) =>
        $"On [{link.Label}]({comment.Url}), {comment.Login} wrote:\n\n{Text(comment)}";

    /// <summary>
    /// The thread line the issue or pull request closing becomes on the task: "was merged" for a pull request that
    /// merged (<see cref="IssueStep.Merged"/>), "was closed" with GitHub's reason otherwise.
    /// </summary>
    public static string ClosedNote(IssueLink link, string reason, bool merged = false) =>
        $"[{link.Label}]({link.Url}) {ClosedWords(reason, merged)}.";

    /// <summary>The thread line the issue being opened again becomes on the task.</summary>
    public static string ReopenedNote(IssueLink link) => $"[{link.Label}]({link.Url}) was reopened.";

    /// <summary>
    /// The thread line another PC's claim becomes on the asking task (<see cref="IssueStep.Claims"/>): "Taken on GitHub:"
    /// and the claim's visible line ("Taken by {login}'s Claude on {machine}."), then the claim's link, so the person can
    /// click through to the thread.
    /// </summary>
    public static string ClaimNote(IssueLink link, IssueComment comment) =>
        $"Taken on GitHub: {Text(comment).Split('\n', 2)[0].Trim()} ([{link.Label}]({comment.Url}))";

    /// <summary>
    /// What the task's session is woken with: the new comments of one issue or pull request, its closing or reopening, in
    /// one message. A pull request is called one (the kind decides the word), and on a pull request the session is told
    /// how to answer: `gh pr comment`, starting with its side's marker line, so the other side (perhaps another session
    /// under the same login) can tell the answer apart; anything that needs its user goes to them first.
    /// </summary>
    public static string Nudge(IssueLink link, IssueStep step) => Nudge(link, step, Kind(link));

    static string Nudge(IssueLink link, IssueStep step, string kind) =>
        string.Join("\n\n", (step.Reopened ? [$"The {kind} [{link.Label}]({link.Url}) was reopened."] : Array.Empty<string>())
            .Concat(step.NewComments.Select(c => $"New on the {kind} [{link.Label}]({c.Url}), from the other side ({c.Login}):\n\n{Text(c)}"))
            .Concat(step.ClosedReason.HasValue ? [$"The {kind} [{link.Label}]({link.Url}) {ClosedWords(step.ClosedReason.Value, step.Merged)}."] : []))
        + $"\n\nDeskbar watches this {kind} for you: carry on as your instructions for it say, and end your turn when you are waiting on the other side again."
        + AnswerHint(link, step.Issue.Side);

    // The word a thread goes by in what Deskbar writes: GitHub's issues API serves both, the link's kind tells them apart.
    static string Kind(IssueLink link) => link.Kind == IssueKind.PullRequest ? "pull request" : "issue";

    // How a pull request side answers. Only the pull request sides get it: the issue sides' instructions (the briefs
    // repository's CLAUDE.md and the pick-up's) already say which marker to write, and their nudge stays as it was. A pull
    // request the Claude inbox took (Picked) answers as its author side, with the author marker (OwnMarker).
    static string AnswerHint(IssueLink link, IssueSide side) =>
        link.Kind == IssueKind.PullRequest && side is IssueSide.Author or IssueSide.Asked or IssueSide.Picked
            ? $" Answer on the pull request with `gh pr comment`, starting with the line `{OwnMarker(side, link.Kind)}`; a question that needs your user goes to them with task ask first."
            : "";

    static string ClosedWords(string reason, bool merged) => merged ? "was merged" : $"was closed{ReasonWords(reason)}";

    static string ReasonWords(string reason) =>
        reason switch
        {
            "completed" => " as completed",
            "not_planned" => " as not planned",
            _ => "",
        };

    /// <summary>
    /// gh's answers for one issue, read: the issue itself (<c>gh api repos/o/r/issues/n</c>, its state and state_reason)
    /// and its comments as JSON lines of {id, login, body, url} (the comments call's --jq). A failure when either does not
    /// read.
    /// </summary>
    public static Result<IssueFacts> Parse(string issueJson, string commentLines)
    {
        try
        {
            using var issue = JsonDocument.Parse(issueJson);
            var root = issue.RootElement;
            var closed = root.TryGetProperty("state", out var state) && state.GetString() == "closed";
            var reason = root.TryGetProperty("state_reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "";
            // The issues API serves a pull request too, with a pull_request object whose merged_at is set once it merged
            // (null while open or closed unmerged). An issue has no such object: never merged.
            var merged = root.TryGetProperty("pull_request", out var pr) && pr.ValueKind == JsonValueKind.Object
                && pr.TryGetProperty("merged_at", out var at) && at.ValueKind == JsonValueKind.String;
            var comments = commentLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line =>
                {
                    using var c = JsonDocument.Parse(line);
                    var e = c.RootElement;
                    return new IssueComment(e.GetProperty("id").GetInt64(), e.GetProperty("login").GetString() ?? "",
                        e.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()! : "",
                        e.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString()! : "",
                        e.TryGetProperty("created", out var t) && t.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(t.GetString(),
                            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                            ? at
                            : null,
                        e.TryGetProperty("association", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : "",
                        e.TryGetProperty("bot", out var bt) && bt.ValueKind == JsonValueKind.True);
                })
                .ToArray();
            return new IssueFacts(closed, reason, comments, merged);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Result.Failure<IssueFacts>($"gh's answer about the issue does not read: {e.Message}");
        }
    }

    /// <summary>The --jq that turns the comments list into one JSON line per comment, as <see cref="Parse"/> reads it.</summary>
    public const string CommentsJq = ".[] | {id, login: .user.login, body, url: .html_url, created: .created_at, association: .author_association, bot: (.user.type == \"Bot\")}";

    /// <summary>
    /// The REST path that lists a repository's issues and pull requests updated since a time, open and closed (PR comment
    /// watch, GitHubCli.Changed). The time is written in UTC with a Z, to the second: the round-trip form ("o") of a
    /// DateTimeOffset ends in "+00:00", and a '+' in a query string reads as a space, which GitHub would not take.
    /// </summary>
    public static string ChangedPath(string owner, string repo, DateTimeOffset since) =>
        $"repos/{owner}/{repo}/issues?state=all&since={since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)}&per_page=100";

    /// <summary>
    /// gh's answer to <see cref="ChangedPath"/> through `--jq ".[].number"`: one number per line (no line when nothing
    /// changed). Anything that is not a number is a failure, not an empty list: an empty list would read as "nothing
    /// changed", and the poll would move its since past a change it never heard of.
    /// </summary>
    public static Result<IReadOnlyList<int>> ParseChanged(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var lines
        && lines.All(line => int.TryParse(line, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            ? Result.Success<IReadOnlyList<int>>(lines.Select(line => int.Parse(line, System.Globalization.CultureInfo.InvariantCulture)).ToArray())
            : Result.Failure<IReadOnlyList<int>>($"gh answered something unexpected for the changed threads: {string.Concat(output.Trim().Take(200))}");
}

/// <summary>Whether a watched thread is an issue or a pull request (PR comment watch).</summary>
public enum IssueKind { Issue, PullRequest }

/// <summary>
/// A GitHub issue or pull request, as a task records it. <see cref="Key"/> is the lower-cased "owner/repo#n", with no
/// kind: GitHub numbers issues and pull requests from one sequence, so the number is unique in a repository either way.
/// </summary>
public sealed record IssueLink(string Owner, string Repo, int Number, IssueKind Kind = IssueKind.Issue)
{
    public string Key => $"{Owner}/{Repo}#{Number}".ToLowerInvariant();

    public string Url => $"https://github.com/{Owner}/{Repo}/{(Kind == IssueKind.PullRequest ? "pull" : "issues")}/{Number}";

    public string Label => $"{Repo}#{Number}";
}

/// <summary>
/// How a thread came onto a task. For an issue: its session filed it (the business side) or it was added to be worked
/// on. For a pull request: it is the task's own or one handed over (<see cref="Author"/>), or one the session asked a
/// question on (<see cref="Asked"/>).
/// </summary>
public enum IssueSide { Filed, Picked, Author, Asked }

/// <summary>
/// An issue on a task and what the watch remembers about it: the newest comment id seen (null until the first look),
/// whether it is closed (a closed own pull request is no longer watched, IssueWatchPoll), and for a picked-up one when it was
/// picked up (<see cref="Since"/>: its first look tells the other side's comments written after that). A pull request
/// recorded as asked, or as the task's own when it was opened, starts with Since too; an own pull request recorded before
/// the PR comment watch existed has neither, so its first look only seeds (TaskBoard.SeedOwnPullThreads).
/// </summary>
public sealed record TaskIssue(IssueLink Link, IssueSide Side, long? LastComment, bool Closed, DateTimeOffset? Since = null);

/// <summary>One comment on an issue: GitHub's id, who wrote it, its text, its link and when it was written.</summary>
public sealed record IssueComment(long Id, string Login, string Body, string Url, DateTimeOffset? Created = null, string Association = "", bool Bot = false);

/// <summary>
/// What GitHub says about one issue or pull request now: closed or not, why (completed, not_planned, or ""), every
/// comment, and for a pull request whether it merged (false for an issue, and by default, so older callers read on).
/// </summary>
public sealed record IssueFacts(bool Closed, string StateReason, IReadOnlyList<IssueComment> Comments, bool Merged = false);

/// <summary>One look's outcome: the issue to remember, the other side's new comments, and the close reason when it just closed.</summary>
public sealed record IssueStep(TaskIssue Issue, IReadOnlyList<IssueComment> NewComments, Maybe<string> ClosedReason)
{
    /// <summary>Whether the issue was closed at the last look and is open now.</summary>
    public bool Reopened { get; init; }

    /// <summary>Whether the close this step tells (<see cref="ClosedReason"/>) was a pull request merging.</summary>
    public bool Merged { get; init; }

    /// <summary>
    /// The claim comments seen this look (Claude inbox, <see cref="InboxRules.ClaimBody"/>): which PC took the thread the
    /// task asked on, oldest first, on an asking task (Filed or Asked) only. Each becomes a line on the task (<see cref="TaskIssues.ClaimNote"/>) and never a wake, so they
    /// are not part of <see cref="Tells"/>.
    /// </summary>
    public IReadOnlyList<IssueComment> Claims { get; init; } = [];

    /// <summary>Whether the task's session has anything to hear. Claims are not: a claim answers nothing.</summary>
    public bool Tells => NewComments.Count > 0 || ClosedReason.HasValue || Reopened;
}
