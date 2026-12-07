using System.Text.Json;
using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

// WHICH TASKS A PULL REQUEST SAYS IT FIXES (Deskbar task 29187cc1, Petre's option A). A pull request on one task often
// fixes others too: personalized-health #712 fixed seven tasks besides its own, and its body linked each of them. But the
// same body also linked two tasks under "Not in this pull request", so "every task link in the body" would have closed
// two tasks the pull request said it left alone. So a link counts only where the body SAYS it is fixed, the way GitHub's
// own closing keywords work:
//
//   - on a line that starts with Fixes, Fixed, Closes, Closed, Resolves or Resolved (after any list marker, quote,
//     heading marks or bold), e.g. "Fixes [task 2baa6b5b](https://deskbar.app/task#2baa6b5b-...)" or
//     "- Closes https://deskbar.app/task#...";
//   - in the list under a line or heading that is only such a word ("Fixes:", "## Fixes", "**Resolves**"), up to the
//     first line that is neither a list item nor blank, or the next heading.
//
// A task link is Deskbar's own web address for a task, https://deskbar.app/task#<full id> (TaskLink.Web), which every
// session already writes in its pull requests. A bare short id is not read: "task 2baa6b5b" in prose is too easily a
// mention rather than a claim. The sessions are told to write the lines this way (SessionBriefing), and a session can
// always say it directly with `task fixes <id>`, so what this misses has a second road.
//
// Read once per merged pull request per Deskbar run, from the body GitHub returns with the state the running-change
// watch already asks for (AskedPullRequests.RestJq carries `body`), so it costs no extra call.
public static class FixLinks
{
    // The words that make a line, or the list under it, a claim of a fix. Case does not matter.
    // "Fixed by <task>" is the opposite claim (this one is the FIXED task), and "Fixed in <task>", "Closed in favour of",
    // "Fixes a regression from" name a task that is not being fixed, so those words right after rule the line out
    // (review finding).
    static readonly Regex Claim = new(@"^(?:fix(?:es|ed)?|close[sd]?|resolve[sd]?)\b(?!\W*(?:by|in|from|since|after|with|a\s+regression)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A line that is only the claim word (with a colon, bold or heading marks around it): the start of a section.
    static readonly Regex SectionHead = new(@"^(?:fix(?:es|ed)?|close[sd]?|resolve[sd]?)\s*:?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // What may come before a line's first word: spaces, list markers ("-", "*", "+", "1.", "1)"), quote marks, heading
    // marks, and bold or italic marks.
    static readonly Regex Lead = new(@"^(?:\s|[-*+>#_]|\d+[.)])*", RegexOptions.CultureInvariant);

    // A line that starts with a claim word, whatever follows: a section item like "- Fixed by <task>" fails Claim and
    // must not count as a plain item of the "Fixes:" list either (review finding).
    static readonly Regex ClaimWord = new(@"^(?:fix(?:es|ed)?|close[sd]?|resolve[sd]?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A list item: what may follow the claim line inside its section.
    static readonly Regex ListItem = new(@"^\s*(?:[-*+]|\d+[.)])\s", RegexOptions.CultureInvariant);

    // Deskbar's web address for a task (TaskLink.Web), with the full id.
    static readonly Regex TaskAddress = new(@"https?://deskbar\.app/task#(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The tasks a pull request body claims to fix (see the header), each once, in the order they appear. Empty for a
    /// body without such a line.
    /// </summary>
    public static IReadOnlyList<Guid> InBody(string body) =>
        body.ReplaceLineEndings("\n").Split('\n')
            .Aggregate((InSection: false, Found: Enumerable.Empty<Guid>()), (state, line) =>
            {
                var words = Words(line);
                var heading = line.TrimStart().StartsWith('#');
                // A claim line counts itself, and when it is only the claim word it opens a section for the lines below.
                if (Claim.IsMatch(words))
                    return (SectionHead.IsMatch(words.Replace("*", "").Replace("_", "")), state.Found.Concat(TasksOn(line)));
                // Inside a section a list item counts and a blank line keeps it open; anything else, or a heading, ends it.
                if (state.InSection && !heading && ListItem.IsMatch(line))
                    return (true, ClaimWord.IsMatch(words) ? state.Found : state.Found.Concat(TasksOn(line)));
                return (state.InSection && !heading && string.IsNullOrWhiteSpace(line), state.Found);
            })
            .Found.Distinct().ToArray();

    /// <summary>
    /// The tasks claimed in the body of a pull request as GitHub's REST answer reshaped by AskedPullRequests.RestJq
    /// prints it (its `body` field, a string or null). Empty when there is no body or the JSON cannot be read: a look that
    /// cannot see the body links nothing, never a guess.
    /// </summary>
    public static IReadOnlyList<Guid> InPullJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                ? InBody(body.GetString()!)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A line's words with its lead (list markers, quotes, heading and emphasis marks) taken off.
    static string Words(string line) => Lead.Replace(line, "").TrimStart('*', '_', ' ');

    static IEnumerable<Guid> TasksOn(string line) =>
        TaskAddress.Matches(line).Select(m => Guid.Parse(m.Groups["id"].Value));
}
