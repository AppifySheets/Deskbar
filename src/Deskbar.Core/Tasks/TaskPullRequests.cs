using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A TASK KNOWS ITS PULL REQUESTS (task e7aa49b1, 2026-11-25). Petre: "when a session creates a pr, add it to the task so
// that i can search by pr id in tasks". Every merge here names a pull request by number, and so does every release note
// and CI run, so the number is what he has in hand when he wants the task behind it.
//
// HOW A PULL REQUEST GETS ON A TASK. Two ways, both through TaskBoard.AddPullRequest onto the session's own task:
//   * by itself: Deskbar's PostToolUse hook (ClaudeHooks in the app) runs when a session's Bash or PowerShell command
//     matches `gh pr create*`, which is how sessions here open pull requests. `gh pr create` prints the new pull
//     request's URL on a line of its own, and Created reads it out of the tool's output. The hook's `if` filter keeps it
//     from running on every other command; that filter is best effort (Claude Code runs the hook anyway when it cannot split a command),
//     so Created checks the command again and ignores anything else.
//   * by hand: `task pr <url> --session <id>`, for a pull request opened some other way (the GitHub web page, `gh api`,
//     a script), or one opened before this existed.
//
// HOW THE SEARCH FINDS IT (Of, Number). The tasks panel's search reads "523", "#523", "PR 523", "pr#523", "Deskbar #523"
// and a pull request's URL as a pull request, and finds every task that has it (TaskSearch.Found). A task's pull
// requests for the search are the ones recorded on it AND the ones linked in its question, status line, description
// and comments: tasks from before this existed link theirs in the thread, and a session's "Merge [Deskbar #530](...)"
// ask is about its own pull request in practice. A thread that only mentions someone else's pull request then turns up
// too, which a search can afford: it shows one task too many, never one too few.
public static class TaskPullRequests
{
    // Where a command of its own starts in a shell line, for the `gh` commands the PostToolUse hook reads (here and in
    // TaskIssues): at the start, or after a separator (; & | && ||, a newline, an opening parenthesis or brace), then any
    // number of `NAME=value` assignments that set the command's environment, as in `GH_PROMPT_DISABLED=1 gh pr create`
    // (Deskbar-reports #117: Claude Code's `Bash(gh pr create*)` filter fires for that line, measured on 2.1.348, but this
    // check used to refuse it, so the pull request never reached the task). A value with spaces in quotes is not read
    // as an assignment; sessions do not write those before gh. A const, so the regexes below can use it while the
    // class's static fields are still being set.
    public const string CommandStart = @"(^|[;&|(){}\n]\s*)(?:[A-Za-z_][A-Za-z0-9_]*=\S*\s+)*";

    // `gh pr create` as a command of its own anywhere in the line (CommandStart). "echo gh pr create" and "gh pr view" do
    // not count.
    static readonly Regex CreateCommand = new(TaskPullRequests.CommandStart + @"gh\s+pr\s+create\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // `gh pr edit` as a command of its own, found the same way (THE BUTTON SURVIVES A REWRITE, see Edited).
    static readonly Regex EditCommand = new(TaskPullRequests.CommandStart + @"gh\s+pr\s+edit\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // What the search box reads as a pull request (see Query), nothing else on the line: "pr" or "pull" (glued to the
    // number or not), or a repository word starting with a letter followed by a space or a '#' (or by "pr", as
    // Deskbar itself names one, "Deskbar PR #523"), then an optional '#' and
    // the number. A word must end before the number, so "1234" is the number 1234 and never the word "123" and 4.
    static readonly Regex Spoken = new(
        @"^\s*(?:(?<word>[A-Za-z][A-Za-z0-9_.-]*)\s+(?:pr|pull)\s*(?=[#\d])|(?<pr>pr|pull)(?![A-Za-z])\s*|(?<word>[A-Za-z][A-Za-z0-9_.-]*)\s*(?=#)|(?<word>[A-Za-z][A-Za-z0-9_.-]*)\s+)?#?(?<number>\d{1,7})\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // WHICH LINKS IN THE OUTPUT ARE THE CREATED ONES (Deskbar-reports #220). The hook gets one output for the whole Bash
    // call, and sessions put more than one command in it: a call that ran `gh pr create` and then `gh issue view --json
    // body` put the pull request that issue's text links, another task's, on this task. So only a line with nothing on it
    // but plain links counts: `gh pr create` and `gh issue create` print the new link on a line of its own, and a session
    // that opens several echoes them together ("$P1 $P2"). JSON, a table row, a sentence or a comment's link
    // (#issuecomment-1) is another command's. Measured on 2027-01-02 in this machine's transcripts: every one of 577 calls
    // whose `gh pr create` link was printed has it on such a line, and so has every one of the 22 for `gh issue create`.
    // Two things this does not do. It does not count: a loop or a shell function runs one `gh pr create` in the text many
    // times. And a bare link another command prints (`gh pr view 9 --json url --jq .url`) still counts, since nothing in
    // the output tells it from a created one.
    static readonly Regex OnlyLinks = new(@"^\s*(?:https?://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/(?:pull|issues)/\d+(?:\s+|$))+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // CAPTURED, THEN PRINTED AMONG OTHER TEXT (review finding): `U=$(gh pr create --fill); echo "PR: $U"`, or the same and
    // then `gh pr comment "$U"`, leaves no line of its own for the link. Only for a command that captures like this, and only
    // when the whole output names one thread, that one counts. Several captured and echoed inside a sentence are still missed:
    // nothing tells them from strangers' links, and `task pr` adds them by hand.
    static readonly Regex Captured = new(@"\$\([^()]*\bgh\s+(?:pr|issue)\s+create\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The links of a command that creates a pull request or an issue which are the created ones: those <paramref name="read"/>
    /// finds on the output's lines of nothing but links, else the only one in the output of a command that captured it
    /// (see above). TaskIssues.Created reads its issues through this too.
    /// </summary>
    public static IReadOnlyList<T> CreatedLinks<T>(string command, string output, Func<string, IReadOnlyList<T>> read)
    {
        var alone = read(string.Join('\n', output.Split('\n').Where(line => OnlyLinks.IsMatch(line))));
        if (alone.Count > 0 || !Captured.IsMatch(command)) return alone;
        var any = read(output);
        return any.Count == 1 ? any : [];
    }

    /// <summary>
    /// The pull requests a session's command created: the GitHub pull request links standing alone in the tool's output
    /// (CreatedLinks) when the command runs `gh pr create`, none otherwise. A failed `gh pr create` that says "a pull
    /// request for branch ... already exists:" and the link on the next line names the branch's pull request, which is this
    /// task's all the same.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> Created(Maybe<string> command, string output) =>
        command.HasValue && CreateCommand.IsMatch(command.Value) ? CreatedLinks(command.Value, output, AskedPullRequests.In) : [];

    /// <summary>
    /// The pull requests a session's `gh pr edit` printed (the URL, which gh prints on success; a failed PostToolUse never
    /// reaches the hook), none for any other command. THE BUTTON SURVIVES A REWRITE (spec
    /// docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button"): a session that rewrites its pull request's
    /// description with `--body` or `--body-file` drops the button above its text, so the hook offers each of these to
    /// PullRequestButtons again, which re-adds a dropped button and leaves one that is there alone.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> Edited(Maybe<string> command, string output) =>
        command.HasValue && EditCommand.IsMatch(command.Value) ? AskedPullRequests.In(output) : [];

    /// <summary>
    /// Every pull request the search counts as the task's (see the header): the recorded ones, then the ones its texts
    /// link, each once.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> Of(TaskItem task) =>
        task.PullRequests
            .Concat(new[] { task.Question.GetValueOrDefault(""), task.StatusLine, task.Description }
                .Concat(task.Comments.Select(c => c.Markdown))
                .SelectMany(AskedPullRequests.In))
            .DistinctBy(p => p.Key)
            .ToArray();

    /// <summary>
    /// What a search text names as a pull request: a URL is that exact pull request (owner, repo and number); "523",
    /// "#523", "PR 523" and "pull 523" are number 523 in any repository; "Deskbar #523" and "Deskbar PR #523" are 523 in a
    /// repository called Deskbar. None for anything else.
    /// </summary>
    public static Maybe<PullRequestQuery> Query(string text)
    {
        var links = AskedPullRequests.In(text);
        if (links.Count == 1 && text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length == 1)
            return new PullRequestQuery(links[0].Number, Maybe.From(links[0].Repo), Maybe.From(links[0].Owner));
        var match = Spoken.Match(text ?? "");
        if (!match.Success || !int.TryParse(match.Groups["number"].Value, out var number)) return Maybe<PullRequestQuery>.None;
        var word = match.Groups["word"];
        return new PullRequestQuery(number, word.Success ? Maybe.From(word.Value) : Maybe<string>.None, Maybe<string>.None);
    }
}

/// <summary>
/// A pull request as the search box names it (TaskPullRequests.Query): its number, and its repository and owner when the
/// text said them. Repository and owner compare without case, as GitHub's do.
/// </summary>
public sealed record PullRequestQuery(int Number, Maybe<string> Repo, Maybe<string> Owner)
{
    public bool Matches(PullRequestLink link) =>
        link.Number == Number
        && Repo.Map(r => r.Equals(link.Repo, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(true)
        && Owner.Map(o => o.Equals(link.Owner, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(true);

    /// <summary>Whether the task has this pull request (TaskPullRequests.Of).</summary>
    public bool Matches(TaskItem task) => TaskPullRequests.Of(task).Any(Matches);
}
