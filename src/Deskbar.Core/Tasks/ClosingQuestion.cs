using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

// WHETHER A SESSION'S REPLY ENDS BY ASKING THE USER SOMETHING (Deskbar task 3255bcf5). The Stop hook reads the turn's
// last assistant message (ClaudeHookEvent.LastMessage, Claude Code's last_assistant_message) and, when this says it closes
// on a question while the session's task has no open question, tells the session to put the question through `task ask`
// (RemoteControl.ClaudeHook, AskedInChat). The case that started it: a session on the bookmarks task answered the user's
// mid-turn question with "Should I add the clipboard item? The build plan is being written now, so it's easy to slip in.",
// ended its turn, and the question never reached Waiting on you. The parked nudge did not catch it because a subagent of
// the session's was still writing the plan, and background work excuses that nudge.
//
// ONLY THE CLOSE COUNTS. A question earlier in a reply has usually been answered by the reply itself ("Why did it fail?
// Because ..."), so only the last paragraph is read, or the last two when the reply ends on a list (a question, then its
// options as bullets). Code, inline code, link targets and bare addresses are removed first, since a URL's query string
// carries a question mark that asks nobody anything.
//
// TWO SIGNS, EITHER IS ENOUGH:
//   * a sentence ending in a question mark: one followed by a space, a line end, the end, or markdown emphasis. A question
//     mark followed by a quote or a bracket is someone else's words being quoted ("here's the stop?": ...) and is skipped;
//   * a phrase that asks for the user's say without a question mark: "should I", "do you want", "let me know",
//     "tell me which", "say if you want", "yes or no", "your call" and their kin.
//
// MEASURED BEFORE TURNING IT ON (2026-12-06, every task session's transcript since 11-29, about 8,200 turns): 60 turns
// ended on a closing question with no `task ask` in the turn. Most of the rest restate a question already open on the
// task ("the question is still open: ..."), which the hook skips because the task has a question. Only 7 of the 60 had
// background work running, the case nothing nudged; the others already got the parked nudge after every reply, which this
// text replaces, so it adds no turns there. Rhetorical questions do slip in ("one of its checks: can X read Y?"), which is
// why the nudge leaves a quiet way out.
public static partial class ClosingQuestion
{
    /// <summary>Whether <paramref name="message"/>, a session's reply, closes by asking the user something.</summary>
    public static bool AsksUser(string? message) =>
        !string.IsNullOrWhiteSpace(message) && Closing(Plain(message)) is var closing
        && (EndsAQuestion().IsMatch(closing) || AsksForTheirSay().IsMatch(closing));

    // The text with what is not prose taken out: fenced code, inline code, headings (a "## What changed?" heading is
    // answered by what follows it), a markdown link's target (its words stay) and bare web addresses (whose trailing
    // punctuation stays, so "is it live at https://deskbar.app?" keeps its question mark).
    static string Plain(string message) =>
        BareAddress().Replace(LinkTarget().Replace(Heading().Replace(InlineCode().Replace(FencedCode().Replace(message, ""), ""), ""), "]"), "");

    // The closing part of the reply. Trailing paragraphs that are only links ("Should I merge it?" then the pull request's
    // link on its own line) are passed over. When the reply then ends on a list, loose or tight, bulleted, numbered,
    // lettered (A. / B)) or bold-lettered (**A**), the whole run of list paragraphs is the close, with the paragraph
    // before it when that one leads into it (ends in a question mark or a colon), so "Which one?" over its options
    // counts and "Why did it fail? Because X. The fix:" over a list of changes is read as the list only. Otherwise the
    // last paragraph.
    static string Closing(string text)
    {
        var paragraphs = Paragraphs().Split(text.Trim()).Select(p => p.Trim()).Where(p => p.Length > 0)
            .Reverse().SkipWhile(p => LinksOnly().IsMatch(p)).Reverse().ToList();
        var list = paragraphs.AsEnumerable().Reverse().TakeWhile(p => ListItem().IsMatch(p)).Reverse().ToList();
        var lead = paragraphs.Count > list.Count ? paragraphs[^(list.Count + 1)] : "";
        return list.Count == 0 ? lead
            : string.Join("\n\n", (lead.EndsWith('?') || lead.EndsWith(':') ? [lead] : Array.Empty<string>()).Concat(list));
    }

    [GeneratedRegex(@"```.*?```", RegexOptions.Singleline)]
    private static partial Regex FencedCode();

    [GeneratedRegex(@"`[^`\n]*`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"\]\([^)\s]*\)")]
    private static partial Regex LinkTarget();

    // Ends on a character that is not sentence punctuation, so a question mark or full stop after the address stays.
    [GeneratedRegex(@"https?://\S*[^\s?.!,;:)]")]
    private static partial Regex BareAddress();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s.*$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex Paragraphs();

    // A paragraph that starts as a list item: "- ", "* ", "1. ", "2) ", "A. ", "b) ", "**A**" or "**B.**".
    [GeneratedRegex(@"^\s*([-*]\s|\d+[.)]\s|[A-Za-z][.)]\s|\*\*[A-Z][.):]?\*\*)")]
    private static partial Regex ListItem();

    // A paragraph of nothing but links (their targets already removed by Plain, so "[words]" pieces) and separators.
    [GeneratedRegex(@"^(\s*\[[^\]]*\][\s,;·|-]*)+$")]
    private static partial Regex LinksOnly();

    // A question mark that ends a sentence: then whitespace, the end, or markdown emphasis (**Which one?**). Not one
    // followed by a quote or a bracket, which closes quoted words.
    [GeneratedRegex(@"\?(?=\s|$|\*|_)")]
    private static partial Regex EndsAQuestion();

    // "tell me", "let me know" and "say" count only as the user's imperative ("Please let me know which", "Just tell me
    // which"), never after an auxiliary or "to", which report what someone else will do ("Deskbar will tell me if CI
    // fails", "will let me know when it finishes", both measured; "it'll tell me").
    [GeneratedRegex(@"\b(should I|shall I|do you want|would you like|would you rather|want me to|yes or no|your call)\b|(?<!\b(will|would|can|could|to|should|may|might|shall|must)\s|'ll\s)\b(let me know|tell me (if|whether|which|what)|say (so|if|yes|which|whether))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AsksForTheirSay();
}
