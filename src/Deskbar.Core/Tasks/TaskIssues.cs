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
// AN UNMARKED COMMENT UNDER ONE'S OWN LOGIN (task a0b3ec76). It used to count as one's own, always. Then a Claude on
// another PC, signed in to GitHub as the same person and never told about markers, answered Deskbar #1071 at
// 2026-12-10 13:27 UTC, and the filing session was never woken. So now the login alone no longer settles it: an unmarked
// comment by one's own login is the other side's unless THIS TASK's sessions posted it. The PostToolUse hook reads the
// comment link `gh issue comment` and `gh pr comment` print (Posted) and TaskService remembers those ids per task and
// thread until a look has passed them.
//
// A TASK'S OWN PULL REQUEST FOLLOWS THE SAME RULE (Deskbar task 384cf3ad). The PR comment watch spec (2026-12-09, "Not in
// this design") used to leave the person's own comments on their sessions' pull requests unheard, on the reasoning that
// they talk to those sessions on the task. The person asked otherwise ("will a comment on a pr or issue wake the
// corresponding task? it should"): a remark written on GitHub, where the diff is, is as much for the session as one
// written on the task. So side Author no longer keeps the login rule: an unmarked comment under one's own login wakes the
// task's session unless its own sessions posted it (`posted`, with Step's PostHold covering a hook still on its way),
// and the session's own answers carry the author marker anyway.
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

    // THE DONE MARKER (Deskbar task f1539add; the BackendAPITasks README, "Finishing an issue"). The side that did the work
    // ends an issue it was asked with one last "Done from our side" comment carrying this line beside its side marker:
    //
    //     **Done from our side.** ...
    //     *<model>*
    //     <!-- deskbar:done -->
    //     <!-- deskbar:business -->
    //
    // It is NOT a side marker: whose comment it is still comes from the side marker (MarkerOf, FromOtherSide). It only
    // says the work is over, so the asking task's session is told to report the outcome and finish (IssueStep.Finished).
    // Looked for among the comment's last few non-empty lines (DoneTailLines), wherever it sits among them, so a
    // signature or the side marker after it does not hide it; deeper than that it is a quote, not the author's word.

    /// <summary>The line a comment from the other side carries when it says the work asked on the thread is finished.</summary>
    public const string DoneMarker = "<!-- deskbar:done -->";

    // How many of a comment's last non-empty lines may hold the done marker: the side marker's TailLines plus one, since
    // the done line usually sits just above the side marker.
    const int DoneTailLines = TailLines + 1;

    /// <summary>
    /// Whether a comment says the work is finished: one of its last few non-empty lines is <see cref="DoneMarker"/>.
    /// Never the first line (review finding 5): MarkerOf reads any Deskbar marker there as the comment's side marker, so a
    /// comment opening with the done line would lose its side and read as the other side's to both.
    /// </summary>
    public static bool HasDoneMarker(string body) =>
        body.Trim().Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(DoneTailLines).Contains(DoneMarker);

    const string MarkerStart = "<!-- deskbar:";

    // WHERE A MARKER LINE SITS (Deskbar-reports #60). Sessions were told to START every comment with it, and a colleague's
    // protocol on one issue said every comment starts with "Client:" or "Server:": its watcher, checking that the body
    // starts with "Client:", never saw a Deskbar session's comment and kept polling after the issue closed. So sessions
    // are now told to END their comments with the marker line, which leaves the first words the author's, and every reader
    // here takes the marker from the first line or the last one: comments written under the old rule (and the briefs
    // repository's CLAUDE.md, which may still say "start") keep reading back as they did.
    //
    // A signature may follow the marker: a session's rules can ask for a closing line of their own (a model name, a
    // "Generated with" footer), so the marker is looked for among the last TailLines non-empty lines, not on the very
    // last one alone (review of the branch, finding 2). Deeper than that it counts for nothing, so a marker quoted in the
    // middle of a long comment is no side's word; a quoted one ("> <!-- ...") is never a whole marker line anyway.

    // How many of a comment's last non-empty lines may hold its side marker.
    const int TailLines = 3;

    /// <summary>
    /// The Deskbar marker line a comment carries, if any: its first line when that is one (the old rule), else a side
    /// marker among its last few lines (the rule since Deskbar-reports #60, see TailLines). Elsewhere it does not count.
    /// </summary>
    public static Maybe<string> MarkerOf(string body) =>
        body.Trim().Split('\n') is var lines && lines[0].Trim() is var first && first.StartsWith(MarkerStart, StringComparison.Ordinal)
            ? first
            : TailMarker(lines).Map(at => lines[at].Trim());

    /// <summary>Whether a comment carries a Deskbar marker line, first or last (<see cref="MarkerOf"/>).</summary>
    public static bool HasMarker(string body) => MarkerOf(body).HasValue;

    /// <summary>Whether a comment's marker line (<see cref="MarkerOf"/>) is the given marker.</summary>
    public static bool HasMarker(string body, string marker) =>
        MarkerOf(body).Map(found => found.StartsWith(marker, StringComparison.Ordinal)).GetValueOrDefault(false);

    // Near the END only the four side markers count. The first line keeps the old rule (anything opening with MarkerStart,
    // more text after its "-->" included), but Deskbar writes other hidden lines at the end of what it posts (an issue's
    // `<!-- deskbar:task ... -->` block, TaskIssueBody; the Start button's marker, PullRequestButtons), and none of those
    // may read as a side's word.
    static readonly IReadOnlySet<string> SideMarkers = new HashSet<string>(StringComparer.Ordinal)
        { BusinessMarker, ExecutorMarker, AuthorMarker, AskerMarker };

    // The index of the side marker line among the last TailLines non-empty lines, the one nearest the end.
    static Maybe<int> TailMarker(string[] lines) =>
        Enumerable.Range(0, lines.Length).Reverse()
            .Where(at => lines[at].Trim().Length > 0)
            .Take(TailLines)
            .TryFirst(at => SideMarkers.Contains(lines[at].Trim()));

    /// <summary>
    /// A comment's text without its Deskbar marker line, first or near the end (<see cref="MarkerOf"/>): what a person
    /// reading it is shown, since the marker means nothing to them.
    /// </summary>
    public static string WithoutMarker(string body)
    {
        var trimmed = body.Trim();
        // The first line's marker: whatever follows its "-->" stays (an old comment could go on on the same line).
        if (trimmed.StartsWith(MarkerStart, StringComparison.Ordinal))
            return trimmed.IndexOf("-->", StringComparison.Ordinal) is var end and >= 0 ? trimmed[(end + 3)..].Trim() : trimmed;
        // A marker near the end: that line goes whole, a signature after it stays.
        var lines = trimmed.Split('\n');
        return TailMarker(lines).Match(
            at => string.Join("\n", lines.Where((_, i) => i != at)).Trim(),
            () => trimmed);
    }

    // A GitHub issue link anywhere in a text. Only /issues/<n>: a pull request's /pull/<n> is AskedPullRequests' business.
    static readonly Regex Link = new(@"https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/issues/(?<number>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // `gh issue create` as a command of its own anywhere in the line, the same rule as TaskPullRequests' CreateCommand.
    static readonly Regex CreateCommand = new(TaskPullRequests.CommandStart + @"gh\s+issue\s+create\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
    /// The issues a session's command filed: the issue links standing alone in the tool's output when the command runs
    /// `gh issue create` (which prints the new issue's link on a line of its own), none otherwise. A link among other text
    /// is another command's of the same call (TaskPullRequests.CreatedLinks, Deskbar-reports #220).
    /// </summary>
    public static IReadOnlyList<IssueLink> Created(Maybe<string> command, string output) =>
        command.HasValue && CreateCommand.IsMatch(command.Value) ? TaskPullRequests.CreatedLinks(command.Value, output, In) : [];

    // `gh pr comment` and `gh issue comment` as commands of their own anywhere in the line (PR comment watch, spec "The flow"
    // step 3), the same rule as CreateCommand: `echo gh pr comment` or a word inside another command's argument is no comment.
    // The issue form (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "With the comment watch and the inbox")
    // is how a session asks on ANOTHER task's Briefing issue: it is recorded as Asked, like a question on a pull request.
    static readonly Regex CommentCommand = new(TaskPullRequests.CommandStart + @"gh\s+pr\s+comment\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex IssueCommentCommand = new(TaskPullRequests.CommandStart + @"gh\s+issue\s+comment\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The link `gh pr comment` / `gh issue comment` prints for the comment it wrote: a thread link followed by
    // #issuecomment-<id>. Review fix 1: only this form counts. A bare /pull/N in the same output is another command's (a
    // compound line's `gh pr view 9` prints a url: line, `gh pr list --json url` prints many), and recording it as asked
    // would wake the session, or start one, on comments on threads it never asked about. Each command only vouches for
    // its own kind of link: `gh pr comment` for /pull/, `gh issue comment` for /issues/.
    static readonly Regex CommentLink = new(@"https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/(?<kind>pull|issues)/(?<number>\d+)#issuecomment-\d+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The threads a session's command commented on: when the command runs `gh pr comment`, the pull requests of the
    /// comment links in the tool's output (<c>.../pull/N#issuecomment-M</c>, what gh prints); when it runs
    /// `gh issue comment`, the issues of <c>.../issues/N#issuecomment-M</c> links. Each once, with its kind; none
    /// otherwise. A bare thread link, or a link of the kind the command does not write, is left out.
    /// </summary>
    public static IReadOnlyList<IssueLink> Commented(Maybe<string> command, string output) =>
        command.HasValue
            ? CommentLink.Matches(output)
                .Select(m => (Match: m, Pull: m.Groups["kind"].Value.Equals("pull", StringComparison.OrdinalIgnoreCase)))
                .Where(x => x.Pull ? CommentCommand.IsMatch(command.Value) : IssueCommentCommand.IsMatch(command.Value))
                .Select(x => int.TryParse(x.Match.Groups["number"].Value, out var n) && n > 0
                    ? new IssueLink(x.Match.Groups["owner"].Value, x.Match.Groups["repo"].Value, n, x.Pull ? IssueKind.PullRequest : IssueKind.Issue)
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
    /// A Briefing issue is the task's own, kept by Deskbar for the business side, so it answers with the business marker
    /// like Filed. Ruling R1 (spec docs/superpowers/specs/2026-12-10-task-issue-design.md): a session that asked on an
    /// ISSUE (Asked) is a worker on another task's briefing, so it writes the executor marker like a picked-up issue and
    /// the briefing's business-marked comments are the other side; Asked on a pull request keeps the asker marker.
    /// <paramref name="clicked"/> (<see cref="TaskIssue.Clicked"/>): a pull request a click on the Start a Deskbar task
    /// button put on the task writes the ASKER marker, since the clicker asks the pull request's owner (whose own task
    /// holds it as Author and writes the author marker); a clicked issue keeps the executor marker.
    /// <paramref name="reviews"/> (<see cref="TaskIssue.Reviews"/>): a pull request the Claude inbox took whose author is
    /// another login is someone else's work handed over for review, so it writes the ASKER marker too.
    /// </summary>
    // Final review of PR 2, I1: with the author marker on both ends, each side read the other's questions and answers as
    // its own, and neither ever woke. The asker marker on the clicker's end is what lets FromOtherSide tell them apart.
    // Deskbar task 7e033766 (stock #757): the same collision came back through the inbox. Zura's task held his own pull
    // request as Author and wrote the author marker; Petre's inbox took it for review (assigned with the `claude` label)
    // as Picked, and a picked pull request wrote the author marker as well. Zura's answer to the review findings read as
    // Petre's own on Petre's board, and the reviewing task never woke. A pull request the inbox took is answered for its
    // owner only when it IS this login's own (the inbox is also how a colleague asks about one of yours); someone else's
    // is reviewed, which is asking its owner, so it takes the asker marker like a click.
    public static string OwnMarker(IssueSide side, IssueKind kind = IssueKind.Issue, bool clicked = false, bool reviews = false) =>
        side switch
        {
            IssueSide.Filed or IssueSide.Briefing => BusinessMarker,
            IssueSide.Picked => kind == IssueKind.PullRequest ? clicked || reviews ? AskerMarker : AuthorMarker : ExecutorMarker,
            IssueSide.Author => AuthorMarker,
            IssueSide.Asked => kind == IssueKind.Issue ? ExecutorMarker : AskerMarker,
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "a side every thread is on"),
        };

    /// <summary>
    /// The marker the task's own side writes on this thread: its side, its kind, whether a click put it there and whether
    /// the inbox handed it someone else's pull request to review.
    /// </summary>
    public static string OwnMarker(TaskIssue issue) => OwnMarker(issue.Side, issue.Link.Kind, issue.Clicked, issue.Reviews);

    /// <summary>
    /// Whether a comment is the other side's: it carries a Deskbar marker that is not this side's, or it carries none and
    /// either a login other than this machine's own GitHub login wrote it, or this login wrote it and it is not one of
    /// <paramref name="posted"/>, the comments this task's own sessions posted (a task's own pull request included, task
    /// 384cf3ad). A
    /// claim comment (<see cref="InboxRules.ClaimOf"/>) is never the other side: it says which PC took the thread, it
    /// answers nothing (<see cref="IssueStep.Claims"/>). <paramref name="clicked"/> is <see cref="TaskIssue.Clicked"/>,
    /// which picks this side's marker (<see cref="OwnMarker(IssueSide, IssueKind, bool, bool)"/>), and so is
    /// <paramref name="reviews"/> (<see cref="TaskIssue.Reviews"/>). A comment carrying this side's own marker is still the
    /// other side's when another login wrote it: this task's sessions post only as this machine's login. A comment among
    /// <paramref name="posted"/> is never the other side's, whatever its marker or login (Deskbar-reports #114).
    /// </summary>
    public static bool FromOtherSide(IssueComment comment, IssueSide side, string me, IssueKind kind = IssueKind.Issue, IReadOnlySet<long>? posted = null,
        bool clicked = false, bool reviews = false) =>
        // An untrusted comment (a stranger's or a bot's) is checked before anything else: no marker vouches for it.
        Trusted(comment) && InboxRules.ClaimOf(comment.Body).HasNoValue &&
        // Deskbar-reports #114: what this task's own sessions posted (the PostToolUse hook read its id from gh's output)
        // is theirs before any marker or login is weighed. A session that opened its own pull request and asked a
        // colleague's Claude to merge it ended its comment with the ASKER marker, as the skill says, while its task holds
        // the pull request as Author and writes the author marker; the marker rule below called that comment the other
        // side's, and the session was woken a minute later with its own words "from the other side". The asker marker is
        // right there and stays: the inbox takes a same-login question only with it (InboxRules.Asks), so a merge asked of
        // one's own login on another PC needs it. The id is the one fact that cannot be mistaken, so it settles it first.
        !(posted?.Contains(comment.Id) ?? false) &&
        // The marker line, first or last (MarkerOf, Deskbar-reports #60). With none, the comment is the other side's
        // whoever wrote it: task a0b3ec76 made one's own login on another PC (another Claude, or the person on GitHub)
        // the other side unless this task's sessions posted it, which `posted` settled above, and task 384cf3ad extended
        // that to a task's own pull request (see the top).
        (!HasMarker(comment.Body)
            // Deskbar task 7e033766: a marker tells two sessions of ONE login apart, and nothing more. Two logins that
            // write the same marker (two Deskbars that each think they are the author side, or an older build on the
            // other end) are still two sides, so this side's own marker under another login wakes too. Without this,
            // a marker collision silences the other side for good, which is what stock #757 hit. A comment this task's
            // sessions posted stays theirs whatever login it shows (a `gh auth switch` or a repository's own GH_TOKEN after
            // `me` was learned), so a session never wakes on its own answer.
            || !HasMarker(comment.Body, OwnMarker(side, kind, clicked, reviews))
            || !string.Equals(comment.Login, me, StringComparison.OrdinalIgnoreCase));

    // The commands that post a comment, each as a command of its own anywhere in the line (the same rule as CommentCommand):
    // `gh issue comment`, `gh pr comment`, and `gh api` sending a body to a thread's comments, which is how some sessions
    // post. The start is TaskPullRequests.CommandStart, as for CommentCommand: were the two to differ, an env-prefixed
    // comment would be heard as asked but not as the task's own, and would wake its session. Review finding 2: a post the hook never sees now wakes its own session a minute later, so the `gh api` form
    // is heard too. Two posts it still cannot learn: `gh issue close --comment` (gh prints no comment link) and a child
    // `claude -p` with no task of its own. Both are rare, and the session's marker line still keeps them its own.
    static readonly Regex PostingCommand = new(
        TaskPullRequests.CommandStart + @"gh\s+((issue|pr)\s+comment\b|api\b[^;&|\n]*/(issues|pulls)/\d+/comments\b[^;&|\n]*(\s-[fF]\s*['""]?body=|--(raw-)?field\s+['""]?body=|--input\b))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The link a post leaves in the output: an issue or pull request link, then #issuecomment-<id>, or #discussion_r<id>
    // for a comment on a line of a pull request's code (`gh api .../pulls/N/comments`, task 384cf3ad). Review finding 3: only
    // a link standing alone on its line (what `gh issue comment` and `gh pr comment` print) or as a JSON "html_url" value
    // (what `gh api` prints for the comment it made) counts, so a compound line's `gh issue view --json comments` cannot
    // pass another PC's comment off as this session's own.
    static readonly Regex PostedLink = new(
        @"(^[ \t]*|""html_url""\s*:\s*"")https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/(?<kind>issues|pull)/(?<number>\d+)#(issuecomment-|discussion_r)(?<id>\d+)(?=[ \t]*\r?$|"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>
    /// The comments a session's command posted (task a0b3ec76): when the command posts comments (`gh issue comment`,
    /// `gh pr comment`, or `gh api` with a body to a thread's comments), the comment links in the tool's output as thread
    /// and GitHub comment id, at most one per posting command in the line and the first ones; none otherwise. The thread's
    /// key is what matters, so its kind is read from the link only to keep it right.
    /// </summary>
    public static IReadOnlyList<PostedComment> Posted(Maybe<string> command, string output) =>
        command.HasValue && PostingCommand.Matches(command.Value).Count is var posts and > 0
            ? PostedLink.Matches(output)
                .Select(m => int.TryParse(m.Groups["number"].Value, out var n) && n > 0 && long.TryParse(m.Groups["id"].Value, out var id)
                    ? new PostedComment(new IssueLink(m.Groups["owner"].Value, m.Groups["repo"].Value, n,
                        m.Groups["kind"].Value.Equals("pull", StringComparison.OrdinalIgnoreCase) ? IssueKind.PullRequest : IssueKind.Issue), id)
                    : null)
                .Where(c => c is not null)
                .Select(c => c!)
                .DistinctBy(c => (c.Link.Key, c.Id))
                .Take(posts)
                .ToArray()
            : [];

    /// <summary>
    /// How long a look holds back an unmarked comment under this machine's own login that this task has not been told it
    /// posted (review finding 1). The session's command returns, then Claude Code starts the PostToolUse hook, and the
    /// hook's pipe call reaches Deskbar about a second later; a look landing in between would wake the session with its
    /// own words. Held, such a comment is decided by the next look, by when the hook has long landed. Generous, for a
    /// local clock a little behind GitHub's.
    /// </summary>
    public static readonly TimeSpan PostHold = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a comment on a line of a pull request's code waits before a look tells it or marks it (task 384cf3ad, Step):
    /// time for every review submitted in the same second to show in the reviews read, which dates its line comments.
    /// </summary>
    public static readonly TimeSpan LineSettle = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The ids, among what this look read, that <paramref name="issue"/> (a step's outcome) has passed: conversation comments
    /// at or below its LastComment and line comments at or before its line mark. TaskService forgets a posted id only once
    /// it is among these (second review, finding 1): line comment ids run in a sequence of their own, far below comment
    /// ids, so "at or below LastComment" alone would forget a posted line comment before its own mark passed it.
    /// </summary>
    public static IReadOnlySet<long> Passed(TaskIssue issue, IssueFacts facts) =>
        facts.Comments.Where(c => c.Id <= (issue.LastComment ?? 0)).Select(c => c.Id)
            .Concat(issue.LastLineAt is null ? [] : (facts.LineComments ?? []).Where(l => !LineNew(l, issue)).Select(l => l.Id))
            .ToHashSet();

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
    //
    // Task a0b3ec76: `posted` is what this task's own sessions posted on the thread (FromOtherSide), so an unmarked comment
    // of theirs under the shared login does not wake them. Review finding 1: given `now`, an unmarked own-login comment
    // younger than PostHold that is not among them may be the session's own whose hook has not landed yet, so the look
    // stops just below the first such comment: nothing from it on is told or counted as seen, and the next look decides.
    //
    // `unclaimed` is the task's TaskItem.Unclaimed (final review of PR 2, M1; spec docs/superpowers/specs/2026-12-10-task-
    // issue-design.md, "A click-made task not yet started"): a click-made task waiting for Start has not claimed its Picked
    // thread, so a claim on it is another PC's Claude taking the thread, which the clicker should see before pressing Start
    // (Start would then lose). Such a task hears claims as an asking task does; once Start has claimed, it is an ordinary
    // receiving task again and hears none. Re-review R4: on that road this PC's own claim (found by `machine`, this PC's
    // id, as ClaudeInbox finds its claims) is left out: it is the claim Start itself, or this PC's inbox, posted, and a
    // "Taken on GitHub" line naming this PC would tell the clicker nothing true about a rival. An asking task keeps
    // hearing this PC's own claims, as before: there the line says whose Claude took the question, this one's included.
    public static IssueStep Step(TaskIssue issue, IssueFacts facts, string me, IReadOnlySet<long>? posted = null, DateTimeOffset? now = null,
        bool unclaimed = false, Guid? machine = null)
    {
        var tells = issue.LastComment is not null || issue.Since is not null;
        var heldFrom = tells && now is { } at
            ? facts.Comments
                .Where(c => c.Id > (issue.LastComment ?? 0) && c.Created > at - PostHold && MaybeOwnPost(c, issue, me, posted))
                .Select(c => (long?)c.Id)
                .Min()
            : null;
        var visible = heldFrom is { } held ? facts.Comments.Where(c => c.Id < held).ToArray() : facts.Comments;
        var newest = visible.Count == 0 ? issue.LastComment ?? 0 : Math.Max(visible.Max(c => c.Id), issue.LastComment ?? 0);
        var window = issue.LastComment is { } last
            ? visible.Where(c => c.Id > last).OrderBy(c => c.Id).ToArray()
            : issue.Since is { } since
                ? visible.Where(c => c.Created > since).OrderBy(c => c.Id).ToArray()
                : [];
        var fresh = window.Where(c => FromOtherSide(c, issue.Side, me, issue.Link.Kind, posted, issue.Clicked, issue.Reviews)).ToArray();
        // Deskbar-reports #109: a pull request's REVIEWS, read beside its comments (facts.Reviews, null when they were not
        // read: an issue, or a caller from before). They keep their own mark, LastReview, since GitHub numbers them apart
        // from comments. The window: after LastReview once a look has read reviews; on a thread's first look ever (no
        // LastComment) after Since, as comments are; otherwise (a thread looked at before reviews were read) none, so an
        // upgrade only learns where its reviews stand. Reviews read with none on the thread still set the mark (to 0), so
        // the first review written later is told and not taken for that upgrade.
        var reviews = facts.Reviews ?? [];
        var reviewWindow = issue.LastReview is { } lastReview
            ? reviews.Where(r => r.Id > lastReview).ToArray()
            : issue.LastComment is null && issue.Since is { } reviewSince
                ? reviews.Where(r => r.Created > reviewSince).ToArray()
                : [];
        var freshReviews = tells ? reviewWindow.Where(r => ReviewFromOtherSide(r, OwnMarker(issue), me)).ToArray() : [];
        var newestReview = facts.Reviews is null
            ? issue.LastReview
            : Math.Max(reviews.Count == 0 ? 0 : reviews.Max(r => r.Id), issue.LastReview ?? 0);
        // Deskbar task 384cf3ad: a pull request's comments on LINES OF THE CODE (facts.LineComments, null when they were
        // not read). GitHub stamps such a comment's id and created_at when it is DRAFTED, and shows it to others only when
        // its review is submitted, so neither can mark what was told: a review drafted for an hour, submitted after a quick
        // line comment of someone else's, would sit below that comment's id and never be told. Parse therefore dates each
        // line comment by its review's submission, and the mark is that time (LastLineAt) with the newest id at that very
        // second (LastLineComment), so two reviews submitted in one second are both told.
        //
        // Whose a line comment is: on a task's OWN pull request the comments' rule (FromOtherSide with `posted`, the hook
        // learning the `#discussion_r` ids a session posts), since the person reviewing their session's work on GitHub
        // writes exactly there, and a young unclaimed one under this login is held as a comment is (PostHold). On every
        // other side the reviews' rule, so a reviewing session's unmarked line comments never wake it.
        var author = issue.Side == IssueSide.Author;
        var allLines = facts.LineComments ?? [];
        var lineHeldAt = author && tells && now is { } lineNow
            ? allLines
                .Where(l => l.Created > lineNow - PostHold && LineNew(l, issue) && MaybeOwnPost(l, issue, me, posted))
                .Select(l => l.Created)
                .Min()
            : null;
        // Second review, finding 2: a review submitted in the very second a look reads the reviews may miss that read, and
        // its line comments (dropped by Parse) can carry a lower id than one the mark takes from that second, which would
        // leave them below the mark for good. So with a clock, a line comment submitted in the last LineSettle waits a look.
        var lines = allLines
            .Where(l => (lineHeldAt is not { } heldAt || l.Created < heldAt) && (now is not { } settleNow || l.Created <= settleNow - LineSettle))
            .ToArray();
        var lineWindow = issue.LastLineAt is not null
            ? lines.Where(l => LineNew(l, issue)).ToArray()
            : issue.LastComment is null && issue.Since is { } lineSince
                ? lines.Where(l => l.Created > lineSince).ToArray()
                : [];
        var freshLines = tells
            ? lineWindow.Where(l => author
                ? FromOtherSide(l, issue.Side, me, issue.Link.Kind, posted, issue.Clicked, issue.Reviews)
                : ReviewFromOtherSide(l, OwnMarker(issue), me)).ToArray()
            : [];
        // The newest line comment seen, by (submitted, id); with none seen the mark only learns that the read happened.
        var newestLine = lines.OrderBy(l => l.Created).ThenBy(l => l.Id).LastOrDefault();
        var (lineAt, lineId) = facts.LineComments is null
            ? (issue.LastLineAt, issue.LastLineComment)
            : newestLine is not null && LineNew(newestLine, issue)
                ? (newestLine.Created, newestLine.Id)
                : (issue.LastLineAt ?? DateTimeOffset.MinValue, issue.LastLineComment ?? 0);
        var claims = issue.Side is IssueSide.Filed or IssueSide.Asked or IssueSide.Briefing
            ? window.Where(c => Trusted(c) && InboxRules.ClaimOf(c.Body).HasValue).ToArray()
            : issue.Side == IssueSide.Picked && unclaimed
                ? window.Where(c => Trusted(c) && InboxRules.ClaimOf(c.Body) is { HasValue: true } pc && pc.Value != machine).ToArray()
                : [];
        // A task's own Briefing issue is opened, closed and reopened by Deskbar itself (TaskIssueWriter) following the task,
        // so its state on GitHub is an echo of what the task already did: telling it would write "was closed" on a task
        // its user just marked done and nudge its session for nothing (spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
        // "Keeping it current"; final review F3). Closed is still updated below, so the record stays true. An Author pull
        // request is quiet for its own reason (the session made it), and an Asked thread before its first look has
        // nothing to compare.
        var tellsState = issue.Side is not (IssueSide.Author or IssueSide.Briefing) && !(issue.Side == IssueSide.Asked && issue.LastComment is null);
        var closed = tellsState && facts.Closed && !issue.Closed ? Maybe.From(facts.StateReason) : Maybe<string>.None;
        var reopened = tellsState && !facts.Closed && issue.Closed;
        // A PICKED PULL REQUEST THAT STOPPED BEING THE USER'S (Deskbar-reports #138): stock#812 was marked ready and assigned
        // to the user, the inbox took it, and ninety minutes later its author put it back in draft and unassigned the user.
        // The look saw nothing (it read only state, comments and reviews), so the task stayed in progress and the briefing
        // kept telling the session to review it and ask, and the session asked its user about a pull request that was no
        // longer theirs. Now the look also reads the draft flag and the assignees: a pull request the inbox took for its
        // assignment (TaskIssue.IsAssignedReview) is WITHDRAWN while it is a draft or this login is not among its assignees.
        // WHAT COUNTS (review of the first cut): a pull request that was already a draft when the inbox took it was assigned
        // as a draft on purpose, so only GOING BACK to draft withdraws it: a draft now that the previous look saw ready
        // (TaskIssue.Draft, null until a look records it, so an upgrade never mistakes an old draft for a new one). Losing
        // the user as an assignee withdraws it whatever its draft state. The user's own pull request, labelled and
        // self-assigned for their Claude to work on, is never a review: it is a draft while being worked on. A closed one
        // keeps its last mark (Closed already silences everything about it). The change either way is told once, and only
        // after an earlier look (LastComment set; Since is set on every picked thread from its take, so it cannot say
        // this), so a first look adopts what it finds silently; an assignment never read (AssigneesRead false, or no login
        // known) counts as still assigned.
        var unassigned = facts.AssigneesRead && me.Length > 0 && !facts.Assignees.Any(a => a.Equals(me, StringComparison.OrdinalIgnoreCase));
        var ownPull = me.Length > 0 && facts.Author.Equals(me, StringComparison.OrdinalIgnoreCase);
        var judged = issue.IsAssignedReview && !ownPull;
        var lookedBefore = issue.LastComment is not null;
        // A PULL REQUEST WITH SOMEONE AT ITS OTHER END MOVED WITHOUT A WORD (Deskbar-reports #143). A colleague's draft was
        // assigned to the user as a draft (so going ready was no "return" from a withdrawal) and its task was put aside
        // until its author marked it ready or answered; she could mark it ready without a comment, and the look, which
        // told only comments, closes and the #138 withdrawals, would never have noticed. Now the look also tells, on such a
        // pull request (a Picked, Filed or Asked side, not the user's own): leaving draft (Readied), the user's review
        // being asked for again (ReviewRequested), and a new head commit (Pushed). Each is told once, only after a look
        // that recorded the state before (Draft, Requested, Head; null until one did), so an upgrade adopts what it finds
        // silently. A closed pull request tells none of them (Closed already says what matters). A push is not told on
        // its own outside a wait on others (TaskService.IssueLooked): it is the other side's move only when this side has
        // finished; while the session still works on it, it reads the pull request as it stands anyway.
        var withOthersPull = issue.Link.Kind == IssueKind.PullRequest && TaskItem.IsWithOthers(issue.Side) && !ownPull;
        var moving = withOthersPull && lookedBefore && !facts.Closed;
        var requestedNow = facts.PullRead && me.Length > 0 && facts.RequestedReviewers.Any(r => r.Equals(me, StringComparison.OrdinalIgnoreCase));
        var wentDraft = facts.Draft && (issue.Withdrawn || issue.Draft == false);
        var withdrawn = judged && (facts.Closed ? issue.Withdrawn : unassigned || wentDraft);
        var draftSeen = (judged || withOthersPull) && !facts.Closed ? facts.Draft : issue.Draft;
        var withdrew = lookedBefore && withdrawn && !issue.Withdrawn;
        var returned = lookedBefore && !withdrawn && issue.Withdrawn;
        // Out of draft and still the user's: not a return (that one is told as Returned, with its own words).
        var readied = moving && issue.Draft == true && !facts.Draft && !withdrawn && !returned;
        var reviewRequested = moving && issue.Requested == false && requestedNow;
        // A push counts only on a pull request out of draft and still the user's (review of the first cut): pushes to a
        // draft are its author's work in progress, which a wait "until it is marked ready" must sleep through, and a
        // withdrawn one is not the user's (#138). Nor one this side made, or a bot (review of the first cut): the session
        // pushing a fix to the colleague's branch just before `task waiting`, the user's "Update branch" (authored by
        // them), or a Dependabot rebase is not the other side's move. A head whose author GitHub did not say counts as
        // theirs: the cost of being wrong is one wake of a session that sees nothing to do.
        var pushedByOther = !facts.HeadByBot && !(me.Length > 0 && facts.HeadBy.Equals(me, StringComparison.OrdinalIgnoreCase));
        var pushed = moving && !facts.Draft && !withdrawn && pushedByOther && facts.PullRead && facts.Head.Length > 0
            && issue.Head is { Length: > 0 } head && !head.Equals(facts.Head, StringComparison.OrdinalIgnoreCase);
        var requestedSeen = withOthersPull && facts.PullRead && !facts.Closed ? requestedNow : issue.Requested;
        var headSeen = withOthersPull && facts.PullRead && facts.Head.Length > 0 ? facts.Head : issue.Head;
        var withdrawnWords = string.Join(" and ", new[] { facts.Draft ? "is a draft" : "", unassigned ? $"is no longer assigned to {me}" : "" }.Where(w => w.Length > 0));
        // Comments, reviews and comments on lines of the code told together, in the order they were written.
        var told = fresh.Concat(freshReviews).Concat(freshLines).OrderBy(c => c.Created ?? DateTimeOffset.MinValue).ToArray();
        // THE OTHER SIDE FINISHED (Deskbar task f1539add). On a thread this task asked on, the work is over when the other
        // side says so with the done marker (DoneMarker, the BackendAPITasks README's "Done from our side" comment), on a
        // Filed issue or an Asked thread; or, on an issue this task FILED, when someone other than this login closes it.
        // A close by this login is this side's own (the asker's Claude closing the issue after reading the Done comment),
        // so it finishes nothing new. When GitHub did not say who closed it, the close counts as the other side's: the
        // cost of being wrong is one extra wake of a session that then sees there is nothing to do. A close only counts
        // when the step tells it (ClosedReason), so it is told once. Asked threads are left out for a bare close: there
        // the thread is someone else's own work, and its close says nothing about the question asked on it.
        var done = issue.Side is IssueSide.Filed or IssueSide.Asked ? told.LastOrDefault(c => HasDoneMarker(c.Body)) : null;
        var closedByOther = issue.Side == IssueSide.Filed && closed.HasValue
            && !string.Equals(facts.ClosedBy, me, StringComparison.OrdinalIgnoreCase);
        // Told once per thread (TaskIssue.FinishTold, review finding 3), until it is reopened.
        var finished = (done is not null || closedByOther) && (reopened || !issue.FinishTold);
        var finishTold = finished || (issue.FinishTold && !reopened);
        return new IssueStep(issue with { LastComment = newest, Closed = facts.Closed, LastReview = newestReview,
                LastLineAt = lineAt, LastLineComment = lineId, FinishTold = finishTold, Withdrawn = withdrawn, Draft = draftSeen,
                Head = headSeen, Requested = requestedSeen },
            told, closed)
        {
            Reopened = reopened,
            Merged = closed.HasValue && facts.Merged,
            Claims = claims,
            Finished = finished,
            DoneComment = finished ? Maybe.From(done) : Maybe<IssueComment>.None,
            Withdrew = withdrew,
            Returned = returned,
            ReturnedFromDraft = returned && issue.Draft == true,
            WithdrawnWords = withdrew ? withdrawnWords : "",
            Readied = readied,
            ReviewRequested = reviewRequested,
            Pushed = pushed,
        };
    }

    // Whether a line comment comes after the task's line mark (Step): submitted later, or in the same second with a higher
    // id. With no mark yet everything is after it.
    static bool LineNew(IssueComment line, TaskIssue issue) =>
        issue.LastLineAt is not { } at
        || line.Created > at
        || (line.Created == at && line.Id > (issue.LastLineComment ?? 0));

    // WHOSE A REVIEW IS (Deskbar-reports #109). The comments' rule, with one difference: an UNMARKED review under this
    // machine's own login is always this side's, on every side. The PostToolUse hook learns the comments a session posts
    // (`posted`), but not the reviews it submits (`gh pr review` prints no link to them), so without this a reviewing
    // session would be woken by its own review a minute later. The reviewer's side tells its reviews apart by the marker
    // line instead: a pull request of another login's that the inbox took for review, or one a click put on a task, writes
    // the ASKER marker (OwnMarker), and its briefing asks it to end its review with that line (SessionBriefing.ColleagueHint).
    // A review carrying the other side's marker wakes this side whatever login wrote it, which is the stock #749 case:
    // the pull request's owner and its reviewer both ran as one person's login, on two PCs. A pull request whose author is
    // this login has no such review to tell: GitHub lets nobody approve or request changes on their own pull request.
    static bool ReviewFromOtherSide(IssueComment review, string ownMarker, string me) =>
        Trusted(review)
        && (HasMarker(review.Body)
            ? !HasMarker(review.Body, ownMarker) || !string.Equals(review.Login, me, StringComparison.OrdinalIgnoreCase)
            : !string.Equals(review.Login, me, StringComparison.OrdinalIgnoreCase));

    // A comment the other side's rule counts only because this task may not have been told yet that it posted it: under
    // this machine's own login and, without being among `posted`, the other side's (review finding 1, Step's hold). That
    // covers the unmarked comment on every side (a task's own pull request too since task 384cf3ad), and since Deskbar-reports #114 also a comment under
    // this login carrying a marker other than this side's: a session that wrote the wrong marker is told it posted the
    // comment by the hook, and the hold gives the hook its time. Such a comment from a second session of this login is
    // the other side's after all, and reaches its session one look later.
    static bool MaybeOwnPost(IssueComment comment, TaskIssue issue, string me, IReadOnlySet<long>? posted) =>
        string.Equals(comment.Login, me, StringComparison.OrdinalIgnoreCase)
        && FromOtherSide(comment, issue.Side, me, issue.Link.Kind, posted, issue.Clicked, issue.Reviews);

    // AN ASK ON ONE'S OWN PULL REQUEST, WHEN THE HOOK MISSED IT (Deskbar-reports #136). The fix for #114 settles a session's
    // asker-marked comment on its own pull request by the comment's id, which the PostToolUse hook reads from gh's output.
    // When that id never arrives (the output thrown away or cut, a post through a form the hook does not hear, a hosted
    // session's hook dropped while the link to this PC was down, a restart between the post and the look), the comment
    // carries the ASKER marker under this login on a thread where this task writes the AUTHOR marker, FromOtherSide calls
    // it the other side's, and the session is woken seconds later with its own words. That is what #136 saw.
    //
    // The board settles it without the hook. On this PC, an asker-marked comment under this login on such a thread can only
    // come from this task's own session (the skill tells it to end a question to a colleague with the asker marker) or from
    // another task here that asked on the thread, and that task holds the thread on a side writing the asker marker
    // (Asked, or a click or review on someone else's pull request: OwnMarker). So when no OTHER task on this board holds
    // the thread on such a side (`othersAsk` false), every asker-marked comment of this login on it is this task's own.
    // The one case this gives up is the same login asking from a second PC that keeps its own task list: rare, and that
    // PC's own task still hears the answer to its question.
    //
    // ONLY THE AUTHOR SIDE (review of the fix, finding 1). A PICKED thread on this login's own pull request writes the author
    // marker too (OwnMarker: the inbox took a same-login ask, InboxRules.Asks), and there the asker-marked comments under
    // this login are exactly the asks it was taken to answer, posted by the author's session on another PC or by a closed
    // Author task taken again. Keyed on the marker, those follow-ups would be swallowed; keyed on the side, they are told.
    // Line comments count as conversation comments do (finding 2): Step judges both with the same posted set.
    /// <summary>
    /// The comments on <paramref name="issue"/> that are this task's own asks although the hook never said so: under
    /// <paramref name="me"/>, carrying <see cref="AskerMarker"/>, conversation or line comments, on a thread the task holds
    /// as its own pull request (<see cref="IssueSide.Author"/>), while no other task on the board writes the asker marker there
    /// (<paramref name="othersAsk"/> false). Empty otherwise. Added to the posted ids for the look (TaskService.IssueLooked).
    /// </summary>
    public static IReadOnlySet<long> OwnAsks(TaskIssue issue, IssueFacts facts, string me, bool othersAsk) =>
        othersAsk || issue.Side != IssueSide.Author
            ? new HashSet<long>()
            : facts.Comments.Concat(facts.LineComments ?? [])
                .Where(c => string.Equals(c.Login, me, StringComparison.OrdinalIgnoreCase) && HasMarker(c.Body, AskerMarker))
                .Select(c => c.Id)
                .ToHashSet();

    /// <summary>
    /// A comment's text as Deskbar shows and sends it: the marker line, first or last, taken off. A review with no text of
    /// its own (only comments on lines of the code, or a bare approval) says so.
    /// </summary>
    public static string Text(IssueComment comment) =>
        WithoutDone(WithoutMarker(comment.Body)) is { Length: > 0 } text || comment.Review.Length == 0
            ? WithoutDone(WithoutMarker(comment.Body))
            : "(no summary; any comments are on lines of the code)";

    // The done marker's line taken out of what a person reads (Deskbar task f1539add): like the side marker it means nothing
    // to them, and the thread line and the nudge already say in words that the other side is done. Only a line that is
    // the marker alone goes, so a quote of it inside a sentence stays.
    static string WithoutDone(string text) =>
        HasDoneMarker(text)
            ? string.Join("\n", text.Split('\n').Where(line => line.Trim() != DoneMarker)).Trim()
            : text;

    // How a review is named in a line or a nudge (Deskbar-reports #109): by its GitHub state. Empty for a comment.
    static string ReviewWords(IssueComment comment) =>
        comment.Review.ToUpperInvariant() switch
        {
            "" => "",
            "CHANGES_REQUESTED" => "a review requesting changes",
            "APPROVED" => "a review approving it",
            "DISMISSED" => "a review, since dismissed",
            _ => "a review",
        };

    /// <summary>The thread line a new comment becomes on the task, so the person reads it in Deskbar.</summary>
    public static string Note(IssueLink link, IssueComment comment) =>
        $"On [{link.Label}]({comment.Url}), {comment.Login} {(comment.Path.Length > 0 ? $"wrote on {LineWords(comment)}" : comment.Review.Length == 0 ? "wrote" : $"left {ReviewWords(comment)}")}:\n\n{Text(comment)}";

    // Where a comment on a line of the code sits (task 384cf3ad), as a line or a nudge names it: the file, in code style.
    static string LineWords(IssueComment comment) => $"a line of `{comment.Path}`";

    /// <summary>
    /// The thread line the issue or pull request closing becomes on the task: "was merged" for a pull request that
    /// merged (<see cref="IssueStep.Merged"/>), "was closed" with GitHub's reason otherwise.
    /// </summary>
    public static string ClosedNote(IssueLink link, string reason, bool merged = false) =>
        $"[{link.Label}]({link.Url}) {ClosedWords(reason, merged)}.";

    /// <summary>
    /// The thread line a picked pull request going back to draft or losing the user becomes on the task (Deskbar-reports
    /// #138, <see cref="IssueStep.Withdrew"/>): what changed, then that it waits for its author. Worded for the person as much
    /// as for Claude, since both read the thread; what the session does about it is in the nudge and the briefing.
    /// </summary>
    public static string WithdrawnNote(IssueLink link, IssueStep step) =>
        $"[{link.Label}]({link.Url}) {step.WithdrawnWords} now: it waits for its author, not for a review.";

    /// <summary>The thread line such a pull request coming back (out of draft and assigned again) becomes on the task.</summary>
    public static string ReturnedNote(IssueLink link) =>
        $"[{link.Label}]({link.Url}) is ready for review and assigned again.";

    /// <summary>The thread line a pull request leaving draft becomes on the task (Deskbar-reports #143, IssueStep.Readied).</summary>
    public static string ReadiedNote(IssueLink link) => $"[{link.Label}]({link.Url}) was marked ready for review.";

    /// <summary>The thread line the user's review being asked for becomes on the task (Deskbar-reports #143).</summary>
    public static string ReviewRequestedNote(IssueLink link, string me) => $"[{link.Label}]({link.Url}) asks for {(me.Length > 0 ? me : "your")}'s review.";

    /// <summary>The thread line a push to the pull request becomes on a task waiting on others (Deskbar-reports #143).</summary>
    public static string PushedNote(IssueLink link) => $"[{link.Label}]({link.Url}) has new commits.";

    // What the session is asked to do about it (Deskbar-reports #138). Withdrawn: the session there had already asked its
    // user about the pull request, so it is told to take any such question back and to stop, not to close the task: the
    // author may well mark it ready again, and then the task is the place the review goes on. Returned: back to the work.
    internal const string WithdrawnHint =
        "Stop working on it and do not ask your user about it: settle any open question of yours about it (`task answered`), put that it waits for its author in your status line, and end your turn. Deskbar keeps watching it and tells you if it comes back.";

    const string ReturnedHint = "Pick its review up again as your instructions for it say.";

    /// <summary>The thread line the issue being opened again becomes on the task.</summary>
    public static string ReopenedNote(IssueLink link) => $"[{link.Label}]({link.Url}) was reopened.";

    /// <summary>
    /// The thread line on a closed task that new activity on its thread reopened (Deskbar task b33b9d9f), written before the
    /// activity itself.
    /// </summary>
    public static string ReawakenedNote(IssueLink link) =>
        $"Reopened: this task was closed, but [{link.Label}]({link.Url}) is still open on GitHub and there is something new on it.";

    /// <summary>
    /// What the session of such a task is told ahead of the news. It may have nothing to do (a "thanks" reopens the task
    /// too, since Deskbar cannot tell a courtesy from a question), so it is told how to finish at once.
    /// </summary>
    public const string ReawakenedHint =
        "Your user had closed this task. Deskbar reopened it because of what is new on its thread, below. If that leaves nothing to do, say so in the status line and finish the task again (`task done`).";

    /// <summary>
    /// The thread line another PC's claim becomes on the asking task (<see cref="IssueStep.Claims"/>): "Taken on GitHub:"
    /// and the claim's visible line ("Taken by {login}'s Deskbar on {machine}."), then the claim's link, so the person can
    /// click through to the thread.
    /// </summary>
    public static string ClaimNote(IssueLink link, IssueComment comment) =>
        $"Taken on GitHub: {Text(comment).Split('\n', 2)[0].Trim()} ([{link.Label}]({comment.Url}))";

    /// <summary>
    /// What the task's session is woken with: the new comments of one issue or pull request, its closing or reopening, in
    /// one message. A pull request is called one (the kind decides the word), and on a pull request the session is told
    /// how to answer: `gh pr comment`, ending with its side's marker line, so the other side (perhaps another session
    /// under the same login) can tell the answer apart; anything that needs its user goes to them first.
    /// </summary>
    public static string Nudge(IssueLink link, IssueStep step) => Nudge(link, step, Kind(link));

    static string Nudge(IssueLink link, IssueStep step, string kind) =>
        string.Join("\n\n", (step.Reopened ? [ReopenedNote(link)] : Array.Empty<string>())
            .Concat(step.NewComments.Select(c => $"New on [{link.Label}]({c.Url}), from the other side ({c.Login}{(c.Path.Length > 0 ? $", on {LineWords(c)}" : c.Review.Length == 0 ? "" : $", {ReviewWords(c)}")}):\n\n{Text(c)}"))
            .Concat(step.ClosedReason.HasValue ? [$"[{link.Label}]({link.Url}) {ClosedWords(step.ClosedReason.Value, step.Merged)}."] : [])
            .Concat(step.Withdrew ? [WithdrawnNote(link, step) + " It is not your user's to review for now. " + WithdrawnHint] : [])
            .Concat(step.Returned ? [ReturnedNote(link) + " " + ReturnedHint] : [])
            // Deskbar-reports #143: the silent moves. "your user" since the nudge is read by the session, not the person.
            .Concat(step.Readied ? [ReadiedNote(link) + " " + ReturnedHint] : [])
            .Concat(step.ReviewRequested && !step.Readied ? [$"Your user's review is asked for on [{link.Label}]({link.Url}). {ReturnedHint}"] : [])
            .Concat(step.Pushed ? [PushedNote(link)] : []))
        + (step.Finished
            ? FinishedHint(link, step, kind)
            : $"\n\nDeskbar watches this {kind} for you: carry on as your instructions for it say, and end your turn when you are waiting on the other side again.")
        + AnswerHint(step.Issue);

    // What a session is asked to do once the other side finished (IssueStep.Finished, Deskbar task f1539add): the rest of
    // the BackendAPITasks README's "Finishing an issue", on the asker's side. Deskbar does not mark the task done itself
    // (the decision on the task: a close can be "not planned", the asker may disagree that it is finished, and the task can
    // hold more than this one thread, a pull request or a deploy still to come), so the session does it, after telling
    // its user.
    static string FinishedHint(IssueLink link, IssueStep step, string kind) =>
        $"\n\nThe other side has finished what was asked on this {kind}"
        + (step.DoneComment.HasValue ? $" (their comment carries `{DoneMarker}`)" : " (they closed it)")
        + ". Tell your user the outcome in plain words"
        + (step.Issue.Side == IssueSide.Filed && !step.Issue.Closed
            ? $", close the {kind} with a link to the comment that settled it (`gh issue close {link.Url} --comment ...`, the comment ending with the line `{OwnMarker(step.Issue)}`)"
            : "")
        + ", then finish your task as your instructions say (`task done`, after `task deployed` where a deploy is involved)."
        + $" If you disagree that it is finished, say why on the {kind} instead and leave it open; if something is left for your user, ask them with `task ask`.";

    /// <summary>
    /// The thread line written when the other side finished (Deskbar task f1539add, review finding 1): a session STARTED
    /// for the news reads only the thread (ClaudeStart.CarryOn), not the nudge, so what to do has to be there too. Worded
    /// for the person as much as for Claude, since both read the thread.
    /// </summary>
    public static string FinishedNote(IssueLink link, IssueStep step) =>
        $"The other side has finished [{link.Label}]({link.Url})"
        + (step.DoneComment.HasValue ? "" : " (they closed it)")
        + ". Claude: tell the user the outcome in plain words"
        + (step.Issue.Side == IssueSide.Filed && !step.Issue.Closed ? $", close the issue with a link to the comment that settled it (ending that comment with `{OwnMarker(step.Issue)}`)" : "")
        + ", then finish this task as your instructions say (`task done`, after `task deployed` where a deploy is involved). If it is not finished, say why on the issue instead.";

    /// <summary>
    /// The one line the task is left with when the other side finished and no session could take it (Deskbar task
    /// f1539add, TaskService.FinishedWithoutSession): the thread and what the other side said, short enough for a status
    /// line. The Done comment's first line of text, or how the issue was closed.
    /// </summary>
    public static string OutcomeLine(IssueLink link, IssueStep step) =>
        step.DoneComment.Match(
            comment => $"Done on {link.Label}: {Shorten(Text(comment).Split('\n', 2)[0].Replace("**", "").Trim(), 90)}",
            () => $"{link.Label} {ClosedWords(step.ClosedReason.GetValueOrDefault(""), step.Merged)} by the other side");

    static string Shorten(string text, int most) => text.Length <= most ? text : text[..(most - 1)].TrimEnd() + "…";

    // The word a thread goes by in what Deskbar writes: GitHub's issues API serves both, the link's kind tells them apart.
    static string Kind(IssueLink link) => link.Kind == IssueKind.PullRequest ? "pull request" : "issue";

    // How a pull request side answers. Only the pull request sides get it: the issue sides' instructions (the briefs
    // repository's CLAUDE.md and the pick-up's) already say which marker to write, and their nudge stays as it was. A pull
    // request the Claude inbox took (Picked) answers as its author side, with the author marker (OwnMarker); one a click put
    // on the task (TaskIssue.Clicked), or one of another login's the inbox took for review (TaskIssue.Reviews, task
    // 7e033766), asks its owner, with the asker marker.
    static string AnswerHint(TaskIssue issue) =>
        issue.Link.Kind == IssueKind.PullRequest && issue.Side is IssueSide.Author or IssueSide.Asked or IssueSide.Picked
            ? $" Answer on the pull request with `gh pr comment`, ending with the line `{OwnMarker(issue)}`; a question that needs your user goes to them with task ask first."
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
    public static Result<IssueFacts> Parse(string issueJson, string commentLines) => Parse(issueJson, commentLines, null);

    /// <summary>
    /// As <see cref="Parse(string, string)"/>, with a pull request's reviews (Deskbar-reports #109) as JSON lines through
    /// <see cref="ReviewsJq"/>; null when they were not asked for (an issue), which leaves <see cref="IssueFacts.Reviews"/> null.
    /// </summary>
    public static Result<IssueFacts> Parse(string issueJson, string commentLines, string? reviewLines) =>
        Parse(issueJson, commentLines, reviewLines, null);

    /// <summary>
    /// As <see cref="Parse(string, string, string?)"/>, with a pull request's comments on lines of the code (task 384cf3ad)
    /// as JSON lines through <see cref="LineCommentsJq"/>; null when they were not read, which leaves
    /// <see cref="IssueFacts.LineComments"/> null.
    /// </summary>
    public static Result<IssueFacts> Parse(string issueJson, string commentLines, string? reviewLines, string? lineCommentLines)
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
            var reviews = reviewLines is null ? null : Lines(reviewLines);
            // Who closed it (Deskbar task f1539add, IssueFacts.ClosedBy): closed_by is null while the thread is open.
            var closedBy = root.TryGetProperty("closed_by", out var by) && by.ValueKind == JsonValueKind.Object
                && by.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
                ? login.GetString()!
                : "";
            // Who opened it and who it is assigned to (Deskbar task 6808d744, IssueFacts.Author and Assignees): the people
            // a task is with, read from the same answer. A bot author reads as none.
            var author = root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                && user.TryGetProperty("login", out var userLogin) && userLogin.ValueKind == JsonValueKind.String
                && !(user.TryGetProperty("type", out var userType) && userType.ValueKind == JsonValueKind.String && userType.GetString() == "Bot")
                ? userLogin.GetString()!
                : "";
            var assignees = root.TryGetProperty("assignees", out var assigned) && assigned.ValueKind == JsonValueKind.Array
                ? assigned.EnumerateArray()
                    .Where(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String)
                    .Select(a => a.GetProperty("login").GetString()!)
                    .ToArray()
                : [];
            return new IssueFacts(closed, reason, Lines(commentLines), merged,
                // A COMMENTED review with no text of its own is only the wrapper GitHub makes around line comments (and
                // each reply in a thread on a line): told through those comments, never on its own (ReviewsJq).
                reviews?.Where(r => r.Review != "COMMENTED" || r.Body.Length > 0).ToArray(),
                // Line comments are dated by their review's submission (Step), so they need the reviews read too.
                lineCommentLines is null || reviews is null ? null : LineCommentLines(lineCommentLines, reviews))
            {
                ClosedBy = closedBy,
                Author = author,
                Assignees = assignees,
                // Deskbar-reports #138: a picked pull request put back in draft or unassigned from the user (Step).
                AssigneesRead = root.TryGetProperty("assignees", out var listed) && listed.ValueKind == JsonValueKind.Array,
                Draft = root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
            };
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Result.Failure<IssueFacts>($"gh's answer about the issue does not read: {e.Message}");
        }
    }

    // JSON lines of {id, login, body, url, created, association, bot} (CommentsJq), for a review also its state
    // (ReviewsJq's "review") and for a comment on a line of the code its file (LineCommentsJq's "path"), read into
    // IssueComments. Throws what Parse catches when a line does not read.
    static IssueComment[] Lines(string lines) =>
        lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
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
                    e.TryGetProperty("bot", out var bt) && bt.ValueKind == JsonValueKind.True,
                    e.TryGetProperty("review", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString()! : "",
                    e.TryGetProperty("path", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString()! : "");
            })
            .ToArray();

    // A pull request's line comments (LineCommentsJq), each dated by when its review was submitted (`reviewId` against the
    // reviews read beside them), since its own created_at is when it was drafted (Step). One whose review is not among them
    // (still a draft, or submitted after the reviews were read) is left for the next look.
    static IssueComment[] LineCommentLines(string lines, IReadOnlyList<IssueComment> reviews)
    {
        // DistinctBy: a list that shifts between pages can name one review twice (second review, finding 4).
        var submitted = reviews.Where(r => r.Created is not null).DistinctBy(r => r.Id).ToDictionary(r => r.Id, r => r.Created!.Value);
        return lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line =>
            {
                using var c = JsonDocument.Parse(line);
                return c.RootElement.TryGetProperty("reviewId", out var r) && r.ValueKind == JsonValueKind.Number
                    && submitted.TryGetValue(r.GetInt64(), out var at)
                    ? Lines(line)[0] with { Created = at }
                    : null;
            })
            .Where(l => l is not null)
            .Select(l => l!)
            .ToArray();
    }

    /// <summary>
    /// Whether gh's answer for <c>repos/o/r/issues/n</c> is a pull request (it carries a pull_request object), whose reviews
    /// the watch then reads too (Deskbar-reports #109). Asked of the answer, not the stored link's kind, so a pull request
    /// stored by an older build as an issue link is still read whole. False for anything that does not read.
    /// </summary>
    public static bool IsPullRequest(string issueJson)
    {
        try
        {
            using var issue = JsonDocument.Parse(issueJson);
            return issue.RootElement.TryGetProperty("pull_request", out var pr) && pr.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The --jq that turns the comments list into one JSON line per comment, as <see cref="Parse"/> reads it.</summary>
    public const string CommentsJq = ".[] | {id, login: .user.login, body, url: .html_url, created: .created_at, association: .author_association, bot: (.user.type == \"Bot\")}";

    /// <summary>
    /// gh's --jq for one pull request (<c>repos/o/r/pulls/n</c>, Deskbar-reports #143): its head commit and the logins whose
    /// review it asks for, as one JSON object, read by <see cref="WithPull"/>.
    /// </summary>
    public const string PullJq = "{head: .head.sha, requested: [.requested_reviewers[]?.login]}";

    /// <summary>
    /// gh's --jq for the head commit (<c>repos/o/r/commits/sha</c>, Deskbar-reports #143): who it is by, read by
    /// <see cref="WithHeadAuthor"/>.
    /// </summary>
    public const string CommitJq = "{login: (.author.login // \"\"), bot: (.author.type == \"Bot\")}";

    /// <summary>
    /// <paramref name="facts"/> with the head commit's author through <see cref="CommitJq"/>; the same facts when it was
    /// not read (null) or does not read, so the push counts as the other side's.
    /// </summary>
    public static IssueFacts WithHeadAuthor(IssueFacts facts, string? commitJson)
    {
        if (string.IsNullOrWhiteSpace(commitJson)) return facts;
        try
        {
            using var commit = JsonDocument.Parse(commitJson);
            var root = commit.RootElement;
            return facts with
            {
                HeadBy = root.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "",
                HeadByBot = root.TryGetProperty("bot", out var b) && b.ValueKind == JsonValueKind.True,
            };
        }
        catch (JsonException)
        {
            return facts;
        }
    }

    /// <summary>
    /// <paramref name="facts"/> with the pull request's own answer through <see cref="PullJq"/> (Deskbar-reports #143); the
    /// same facts when it was not read (null) or does not read, so the look goes on as it did before.
    /// </summary>
    public static IssueFacts WithPull(IssueFacts facts, string? pullJson)
    {
        if (string.IsNullOrWhiteSpace(pullJson)) return facts;
        try
        {
            using var pull = JsonDocument.Parse(pullJson);
            var root = pull.RootElement;
            var head = root.TryGetProperty("head", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString()! : "";
            var requested = root.TryGetProperty("requested", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!).ToArray()
                : [];
            return facts with { PullRead = head.Length > 0, Head = head, RequestedReviewers = requested };
        }
        catch (JsonException)
        {
            return facts;
        }
    }

    /// <summary>
    /// gh's --jq for a pull request's reviews (<c>repos/o/r/pulls/n/reviews</c>, Deskbar-reports #109): the comment shape of
    /// <see cref="CommentsJq"/> plus the review's state. A PENDING review is a draft only its writer sees, left out. A
    /// COMMENTED review with no text is read (its submission dates its line comments, task 384cf3ad) but never told:
    /// GitHub makes one for every single comment on a line of the code and every reply in such a thread, and those line
    /// comments (<see cref="LineCommentsJq"/>) tell what was said (Parse).
    /// </summary>
    public const string ReviewsJq = ".[] | select(.state != \"PENDING\") | {id, login: .user.login, body: (.body // \"\"), url: .html_url, created: .submitted_at, association: .author_association, bot: (.user.type == \"Bot\"), review: .state}";

    /// <summary>
    /// gh's --jq for a pull request's comments on lines of the code (<c>repos/o/r/pulls/n/comments</c>, Deskbar task
    /// 384cf3ad): the comment shape of <see cref="CommentsJq"/> plus the file the comment sits on and the review it was
    /// submitted with, whose submission dates it (Parse). Replies in a thread on a line are comments of the same list, so
    /// they are told too.
    /// </summary>
    public const string LineCommentsJq = ".[] | {id, login: .user.login, body, url: .html_url, created: .created_at, association: .author_association, bot: (.user.type == \"Bot\"), path, reviewId: .pull_request_review_id}";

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

    // ASKED FROM THE HOUR, SO GITHUB CAN ANSWER 304 (Deskbar task 6ac96ad2, measured 2026-12-13). The poll asks each
    // repository every minute from a since that moves every minute, so no two questions were alike and none could carry
    // an ETag: about ten repositories cost about 600 of the login's 5,000 REST calls an hour. Asked from the start of the
    // since's UTC hour instead, the question stays the same for up to an hour, so GitHub answers 304 (free) while no
    // thread in the repository moved: measured, ten such repeats moved `used` by the background spend alone. The answer
    // then covers more than was asked (everything since the hour), so each line carries its updated_at and
    // ParseChangedSince keeps only what moved since the poll's real since. A 304 hands back the remembered lines, read
    // against the newer since, which is still right: nothing moved meanwhile.

    /// <summary>
    /// <see cref="ChangedPath"/> asked from the start of <paramref name="since"/>'s UTC hour, one page of up to
    /// <see cref="ChangedPage"/> threads, read through <see cref="ChangedJq"/>. A full page may have more behind it, and
    /// GitHubCli.Changed then asks the exact, paginated <see cref="ChangedPath"/> instead.
    /// </summary>
    public static string ChangedHourPath(string owner, string repo, DateTimeOffset since) =>
        ChangedPath(owner, repo, HourOf(since));

    /// <summary>The page size of <see cref="ChangedHourPath"/>: an answer of this many lines may have more pages.</summary>
    public const int ChangedPage = 100;

    /// <summary>The --jq of <see cref="ChangedHourPath"/>: one line per thread, its number and its updated_at.</summary>
    public const string ChangedJq = ".[] | \"\\(.number) \\(.updated_at)\"";

    /// <summary>
    /// gh's answer to <see cref="ChangedHourPath"/> through <see cref="ChangedJq"/>: the numbers of the threads updated at
    /// or after <paramref name="since"/>. Anything that does not read is a failure, as for <see cref="ParseChanged"/>.
    /// </summary>
    public static Result<IReadOnlyList<int>> ParseChangedSince(string output, DateTimeOffset since)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var read = lines.Select(ReadChanged).ToArray();
        return read.All(r => r.HasValue)
            ? Result.Success<IReadOnlyList<int>>(read.Where(r => r.Value.Updated >= ToSecond(since)).Select(r => r.Value.Number).ToArray())
            : Result.Failure<IReadOnlyList<int>>($"gh answered something unexpected for the changed threads: {string.Concat(output.Trim().Take(200))}");
    }

    // "123 2026-12-13T01:02:03Z": a number, a space and a time.
    static Maybe<(int Number, DateTimeOffset Updated)> ReadChanged(string line) =>
        line.Split(' ', 2) is [var number, var updated]
        && int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
        && DateTimeOffset.TryParse(updated, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            ? Maybe.From((n, at))
            : Maybe<(int, DateTimeOffset)>.None;

    // The since as ChangedPath writes it, to the second: the plain question's answer included a thread updated within
    // the second before the exact since, so this keeps the same threads.
    static DateTimeOffset ToSecond(DateTimeOffset time) => time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond));

    static DateTimeOffset HourOf(DateTimeOffset time) =>
        new(time.UtcDateTime.Date.AddHours(time.UtcDateTime.Hour), TimeSpan.Zero);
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

    /// <summary>How Deskbar names it: "db-scripts issue #12", "stock PR #812" (GitHubNames).</summary>
    public string Label => GitHubNames.Name(Repo, Kind, Number);
}

/// <summary>
/// How a thread came onto a task. For an issue: its session filed it (the business side) or it was added to be worked
/// on. For a pull request: it is the task's own or one handed over (<see cref="Author"/>), or one the session asked a
/// question on (<see cref="Asked"/>).
/// </summary>
// Briefing (task issue, spec docs/superpowers/specs/2026-12-10-task-issue-design.md): the task's OWN issue, kept by
// Deskbar. Behaves as Filed wherever a side is switched on; appended last so stored order is untouched.
public enum IssueSide { Filed, Picked, Author, Asked, Briefing }

/// <summary>
/// An issue on a task and what the watch remembers about it: the newest comment id seen (null until the first look),
/// whether it is closed (a closed own pull request is no longer watched, IssueWatchPoll), and for a picked-up one when it was
/// picked up (<see cref="Since"/>: its first look tells the other side's comments written after that). A pull request
/// recorded as asked, or as the task's own when it was opened, starts with Since too; an own pull request recorded before
/// the PR comment watch existed has neither, so its first look only seeds (TaskBoard.SeedOwnPullThreads).
/// <see cref="Clicked"/>: the thread came onto the task from a click on the "Start a Deskbar task" button
/// (TaskService.TakeClicked), not from the inbox's take; it decides the marker a picked-up pull request writes
/// (<see cref="TaskIssues.OwnMarker(TaskIssue)"/>).
/// <see cref="Reviews"/>: the inbox took a pull request whose author is another login (TaskService.TakeThread), so this
/// task reviews someone else's work and asks its owner, with the asker marker, as a click does.
/// </summary>
// Clicked (final review of PR 2, I1; spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button"): a
// click on someone's pull request is a question put to its owner, so that task asks; a pull request the inbox took is
// answered for its owner. Both are Picked, so the side alone cannot tell them apart and the bit is kept beside it,
// persisted (JsonTaskStore writes it only when true).
// Reviews (Deskbar task 7e033766, stock #757): "answered for its owner" held only while the pull request the inbox took
// was this login's own. Someone else's pull request assigned for review is the owner's to answer for, and their own
// Deskbar holds it as Author with the author marker, so this side asks. A separate bit, not Clicked: a click-made task is
// the person's own and waits for Start (TaskItem.Unclaimed, the briefing's "clicked to ask its owner" words), and none of
// that is true of a review the inbox took. Persisted the same way (written only when true).
//
// LastReview (Deskbar-reports #109): the newest pull request REVIEW a look has passed, as LastComment is for comments. A
// separate mark because GitHub numbers reviews from a sequence of their own: on stock #749 the review was 6321814820 and a
// comment written before it 7678425376, so one high-water mark over both would skip every review (or every comment). Null
// until the first look that reads reviews; a thread looked at before this existed (LastComment set, LastReview null) only
// learns where its reviews stand on that look, so an upgrade wakes nobody with old reviews (TaskIssues.Step).
//
// Announced (Deskbar task ea466083): a session of the task has posted a comment on this thread (TaskService.CommentsPosted,
// from the PostToolUse hook). On a colleague's issue (side Picked) the only line the colleague saw was the claim, "Taken by
// <login>'s Claude on <PC>", which says nothing of what is being done. Until this is true, every prompt line asks the
// session to open with a comment saying it has started and what it understood (SessionBriefing.ColleagueHint). Kept on
// the board, not in memory, so a restart does not ask a second time.
//
// LastLineAt and LastLineComment (Deskbar task 384cf3ad): how far a look has passed a pull request's comments on LINES OF
// THE CODE, as the submission time of the newest one's review and that comment's id (TaskIssues.Step says why a time and
// not an id). Null until the first look that reads them (MinValue and 0 once a look read none); a thread looked at before
// (LastComment set) only learns where they stand on that look, so an upgrade wakes nobody with old line comments.
public sealed record TaskIssue(IssueLink Link, IssueSide Side, long? LastComment, bool Closed, DateTimeOffset? Since = null, bool Clicked = false,
    bool Reviews = false, long? LastReview = null, bool Announced = false, DateTimeOffset? LastLineAt = null, long? LastLineComment = null,
    bool FinishTold = false, bool Withdrawn = false, bool? Draft = null, string? Head = null, bool? Requested = null, bool OwnTask = false,
    bool HeardClosed = false)
{
    /// <summary>
    /// Whether this thread is a pull request the Claude inbox took because it was assigned to the user (Picked, not
    /// clicked): the only kind whose draft state and assignment decide whether it is the user's to review (Withdrawn).
    /// </summary>
    public bool IsAssignedReview => Side == IssueSide.Picked && Link.Kind == IssueKind.PullRequest && !Clicked;
}
// Withdrawn (Deskbar-reports #138): the last look found this picked pull request (IsAssignedReview) back in draft or no
// longer assigned to the user, so it is not theirs to review for now. The briefing stops calling it "assigned to your
// user" (SessionBriefing.ColleagueHint) and the look tells the session once when it changes either way
// (IssueStep.Withdrew, IssueStep.Returned). Persisted (JsonTaskStore writes it only when true).
// Draft: whether the last look saw such a pull request as a draft, null until one recorded it (or on any other thread), so
// that only going back to draft withdraws it (TaskIssues.Step). Persisted when set. Deskbar-reports #143: recorded on every
// pull request with someone at its other end too (not only an assigned review), so its leaving draft is seen
// (IssueStep.Readied).
// Head and Requested (Deskbar-reports #143): on a pull request with someone at its other end, the head commit's sha the last
// look saw and whether the user was among its requested reviewers then; null until a look that read the pull request
// recorded them, so an upgrade never mistakes the first reading for a change. Their changes are IssueStep.Pushed and
// IssueStep.ReviewRequested. Persisted when set.
// OwnTask (Deskbar task 67e79615): this thread is the briefing issue of ANOTHER task on this same board, so the user's own
// task is at its other end, not a colleague. TaskBoard.WithOwnTaskThreadsMarked sets it, and TaskItem.IsWithOthers reads it.
// Persisted (JsonTaskStore writes it only when true), and worked out again on every load, so an entry stored before it
// existed reads right too.
// HeardClosed (Deskbar task b33b9d9f): what a look finds new on this thread while the task is closed reopens the task
// (TaskService.IssueLooked). TaskBoard sets it on every thread of a task the moment it closes. A task closed by a build from
// before this has it unset: its first look only learns where the thread stands and sets it, so an upgrade does not bring back
// every task closed over the past months whose thread somebody wrote on since. Persisted (JsonTaskStore, only when true).
// FinishTold (Deskbar task f1539add, review finding 3): a look already told the task that the other side finished this
// thread (IssueStep.Finished), so a second sign of it (the Done comment, then a close by another login or GitHub's own
// close on a merge) does not wake the session again while it waits on a deploy or on its user. Reopening the thread
// clears it, so a new finish after a reopen counts. Persisted (JsonTaskStore writes it only when true).

/// <summary>A comment a task's own session posted on a thread, as its command's output named it (task a0b3ec76).</summary>
public sealed record PostedComment(IssueLink Link, long Id);

/// <summary>
/// One comment on an issue: GitHub's id, who wrote it, its text, its link and when it was written. A pull request review
/// (Deskbar-reports #109) is read into the same shape with <paramref name="Review"/> set to GitHub's state for it
/// (APPROVED, CHANGES_REQUESTED, COMMENTED, DISMISSED); a comment leaves it empty. A comment on a line of a pull request's
/// code (task 384cf3ad) carries <paramref name="Path"/>, the file it sits on; every other comment leaves it empty.
/// </summary>
public sealed record IssueComment(long Id, string Login, string Body, string Url, DateTimeOffset? Created = null, string Association = "", bool Bot = false,
    string Review = "", string Path = "");

/// <summary>
/// What GitHub says about one issue or pull request now: closed or not, why (completed, not_planned, or ""), every
/// comment, and for a pull request whether it merged (false for an issue, and by default, so older callers read on).
/// <paramref name="Reviews"/> are a pull request's submitted reviews (Deskbar-reports #109), each an IssueComment with its
/// Review state; empty for an issue, and by default. <paramref name="LineComments"/> are a pull request's comments on lines
/// of its code (task 384cf3ad), each with its Path; null when they were not read (an issue, or a token that cannot).
/// </summary>
public sealed record IssueFacts(bool Closed, string StateReason, IReadOnlyList<IssueComment> Comments, bool Merged = false,
    IReadOnlyList<IssueComment>? Reviews = null, IReadOnlyList<IssueComment>? LineComments = null)
{
    /// <summary>
    /// The login that closed it (the issues API's closed_by), "" while open or when GitHub did not say. Step reads it so
    /// that this side's own close (the asker's Claude closing the issue after the other side's Done comment) does not
    /// count as the other side finishing (Deskbar task f1539add).
    /// </summary>
    public string ClosedBy { get; init; } = "";

    /// <summary>
    /// Who opened the thread (the issues API's user.login), "" for a bot or when GitHub did not say (Deskbar task
    /// 6808d744): a colleague's pull request the task asked on is with its author even before they answer.
    /// </summary>
    public string Author { get; init; } = "";

    /// <summary>
    /// The thread's assignees' logins, empty when none or not read (Deskbar task 6808d744): an issue filed for a colleague
    /// is with its assignee.
    /// </summary>
    public IReadOnlyList<string> Assignees { get; init; } = [];

    /// <summary>
    /// Whether GitHub's answer carried the assignees at all (Deskbar-reports #138): only then does an empty
    /// <see cref="Assignees"/> mean nobody is assigned, so a picked pull request can be judged to have lost its user.
    /// Facts made without them (tests, older paths) leave it false and are never read as an unassignment.
    /// </summary>
    public bool AssigneesRead { get; init; }

    /// <summary>
    /// Whether the pull request is a draft (Deskbar-reports #138): the issues API serves a top-level <c>draft</c> for a pull
    /// request (measured 2026-12-18 on cli/cli, true on a draft and false otherwise). Always false for an issue.
    /// </summary>
    public bool Draft { get; init; }

    /// <summary>
    /// Whether the pull request itself was read (<c>pulls/N</c> through <see cref="TaskIssues.PullJq"/>, Deskbar-reports #143):
    /// only then do <see cref="Head"/> and <see cref="RequestedReviewers"/> say anything. False for an issue, a token that
    /// cannot read pull requests, and facts made without it (tests, older paths), which then never read as a change.
    /// </summary>
    public bool PullRead { get; init; }

    /// <summary>The pull request's head commit sha (Deskbar-reports #143), "" when not read: a new one is a push.</summary>
    public string Head { get; init; } = "";

    /// <summary>
    /// The logins whose review the pull request asks for now (its requested_reviewers, Deskbar-reports #143), empty when none
    /// or not read. GitHub takes a login off once it submits a review and puts it back on a re-request, so the user turning
    /// up here again is a new request.
    /// </summary>
    public IReadOnlyList<string> RequestedReviewers { get; init; } = [];

    /// <summary>
    /// The login GitHub links the head commit's author to (<c>commits/sha</c> through <see cref="TaskIssues.CommitJq"/>,
    /// Deskbar-reports #143), "" when not read or not linked: a push by this login is not the other side's move.
    /// </summary>
    public string HeadBy { get; init; } = "";

    /// <summary>Whether that author is a bot (Dependabot, Renovate): its push is not the other side's move either.</summary>
    public bool HeadByBot { get; init; }
}

/// <summary>One look's outcome: the issue to remember, the other side's new comments, and the close reason when it just closed.</summary>
public sealed record IssueStep(TaskIssue Issue, IReadOnlyList<IssueComment> NewComments, Maybe<string> ClosedReason)
{
    /// <summary>Whether the issue was closed at the last look and is open now.</summary>
    public bool Reopened { get; init; }

    /// <summary>Whether the close this step tells (<see cref="ClosedReason"/>) was a pull request merging.</summary>
    public bool Merged { get; init; }

    /// <summary>
    /// The claim comments seen this look (Claude inbox, <see cref="InboxRules.ClaimBody"/>): which PC took the thread the
    /// task asked on, oldest first, on an asking task (Filed, Asked or Briefing) or a click-made task still waiting for
    /// Start (Picked on an Unclaimed task) only. Each becomes a line on the task (<see cref="TaskIssues.ClaimNote"/>) and never a wake, so they
    /// are not part of <see cref="Tells"/>.
    /// </summary>
    public IReadOnlyList<IssueComment> Claims { get; init; } = [];

    /// <summary>
    /// The other side finished what this task asked on the thread (Deskbar task f1539add): a comment of theirs carrying
    /// <see cref="TaskIssues.DoneMarker"/> on a Filed issue or an Asked thread, or a Filed issue closed by another login.
    /// TaskService.IssueLooked then lets the nudge start a session, and has the task handed to its user when none can.
    /// </summary>
    public bool Finished { get; init; }

    /// <summary>The newest told comment carrying the done marker, when that is what <see cref="Finished"/> rests on.</summary>
    public Maybe<IssueComment> DoneComment { get; init; }

    /// <summary>Whether the task's session has anything to hear. Claims are not: a claim answers nothing.</summary>
    public bool Tells => NewComments.Count > 0 || ClosedReason.HasValue || Reopened || Withdrew || Returned || Readied || ReviewRequested;

    /// <summary>
    /// Whether anything moved on the thread at all: <see cref="Tells"/>, or a push (Deskbar-reports #143), which only a task
    /// waiting on others hears (TaskService.IssueLooked).
    /// </summary>
    public bool Moves => Tells || Pushed;

    /// <summary>
    /// The other side moved on a pull request with someone at its other end without a word (Deskbar-reports #143): out of
    /// draft, the user's review asked for again, or a push. What ends a wait on others besides a comment.
    /// </summary>
    // ReturnedFromDraft, not Returned (review of the first cut): a return by re-assignment alone is a new arrival the
    // inbox wakes the task for itself (InboxRules), and two wakes for one event would be paid twice.
    public bool MovedSilently => Readied || ReviewRequested || Pushed || ReturnedFromDraft;

    /// <summary>Such a pull request left draft since the last look, still the user's (Deskbar-reports #143).</summary>
    public bool Readied { get; init; }

    /// <summary>The user's review is asked for on such a pull request, where the last look found it was not (Deskbar-reports #143).</summary>
    public bool ReviewRequested { get; init; }

    /// <summary>Such a pull request's head commit changed since the last look: someone pushed (Deskbar-reports #143).</summary>
    public bool Pushed { get; init; }

    /// <summary>
    /// A pull request the inbox took for its assignment went back to draft or lost this login as an assignee since the last
    /// look (Deskbar-reports #138, TaskIssue.Withdrawn): it is not the user's to review for now.
    /// </summary>
    public bool Withdrew { get; init; }

    /// <summary>Such a pull request is out of draft and assigned to this login again since the last look.</summary>
    public bool Returned { get; init; }

    /// <summary>
    /// <see cref="Returned"/> by leaving draft (the previous look saw a draft), not only by being assigned again: a
    /// re-assignment alone is already a new arrival in the Claude inbox, which wakes the task itself (InboxRules), so
    /// only this case needs the look to start a session.
    /// </summary>
    public bool ReturnedFromDraft { get; init; }

    /// <summary>What happened when <see cref="Withdrew"/>, as words after the pull request's name ("is a draft and is no
    /// longer assigned to login"); empty otherwise.</summary>
    public string WithdrawnWords { get; init; } = "";
}
