using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// HOW DESKBAR NAMES A GITHUB THREAD (Deskbar task d7fe85a5: "always show if it's an issue or a pr in text and links;
/// gh-12 is what? give it better names"). GitHub numbers issues and pull requests from one sequence, so "db-scripts #12"
/// or "GH-12" does not say which of the two it is. Every name Deskbar writes says the repository, the kind and the number:
/// "db-scripts issue #12", "stock PR #812" (<see cref="Name"/>, behind IssueLink.Label, PullRequestLink.Label and the title
/// of a task made from a thread, InboxRules.TaskTitle).
/// Claude sessions write links of their own, mostly "[stock #812](https://github.com/.../pull/812)". The address knows the
/// kind, so the kind is put into the words where the link is SHOWN (<see cref="LinkText"/>): the stored text stays as
/// written, and links written before this existed say it too.
/// </summary>
public static class GitHubNames
{
    /// <summary>The kind as a name says it: "PR" or "issue".</summary>
    public static string Word(IssueKind kind) => kind == IssueKind.PullRequest ? "PR" : "issue";

    /// <summary>A thread's name: "stock PR #812", "db-scripts issue #12".</summary>
    public static string Name(string repo, IssueKind kind, int number) => $"{repo} {Word(kind)} #{number}";

    // An address inside a GitHub issue or pull request, whatever follows the number (/files, #issuecomment-1, ?w=1).
    static readonly Regex Thread = new(@"^https?://(?:www\.)?github\.com/[\w.-]+/[\w.-]+/(?<kind>issues|pull)/(?<number>\d+)(?!\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The words that say the kind. Not preceded by a letter or a dash, so a repository called "deskbar-issues" says nothing.
    const string KindWord = @"(?<![\w-])(?:PRs?|pull(?:\s+requests?)?|issues?)";

    // Every "#<number>" in a link's words. `said` is the kind already in front of it, with or without the repository
    // between ("PR #12", "pull request stock#12"). `gap` is the space, if any, after the repository's name.
    static readonly Regex Numbered = new(
        $@"(?<said>{KindWord}\s*(?:(?<=\s)[\w./-]+\s*)?)?(?<gap>(?<=[\w.-])\s*)?#(?<number>\d+)(?!\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The kind said right before the link: "Merge PR [stock #812](...)".
    static readonly Regex SaidBefore = new($@"{KindWord}[\s:]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A markdown link, its address bare or in angle brackets.
    static readonly Regex Link = new(@"\[(?<text>[^\]\n]*)\]\((?<url>[^)\n]*)\)", RegexOptions.Compiled);

    /// <summary>
    /// A link's words with the kind of the thread it leads to put before that thread's number: "stock #812" leading to a
    /// pull request reads "stock PR #812", "db-scripts#12" leading to an issue "db-scripts issue #12". Unchanged when the
    /// address is no GitHub thread, when the words do not hold the thread's number ("the grid fix"), and when they or the
    /// text just <paramref name="before"/> the link already say the kind.
    /// </summary>
    public static string LinkText(string text, string url, string before = "")
    {
        var thread = Thread.Match(url.Trim().TrimStart('<'));
        if (!thread.Success || SaidBefore.IsMatch(before)) return text;
        var word = Word(thread.Groups["kind"].Value.Equals("pull", StringComparison.OrdinalIgnoreCase) ? IssueKind.PullRequest : IssueKind.Issue);
        return Numbered.Replace(text, m =>
            m.Groups["said"].Success || m.Groups["number"].Value != thread.Groups["number"].Value ? m.Value
            : m.Groups["gap"].Success ? $" {word} #{m.Groups["number"].Value}"
            : $"{word} #{m.Groups["number"].Value}");
    }

    /// <summary>The text with each markdown link replaced by its words alone, as <see cref="LinkText"/> shows them.</summary>
    public static string PlainLinks(string markdown) =>
        Link.Replace(markdown, m => LinkText(m.Groups["text"].Value, m.Groups["url"].Value, markdown[..m.Index]));
}
