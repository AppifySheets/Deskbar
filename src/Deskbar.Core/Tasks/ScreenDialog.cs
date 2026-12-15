using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A QUESTION ONLY THE SCREEN SHOWS, PUT ON THE TASK WITH ITS ANSWERS (Deskbar task bf518019, 2026-12-15).
//
// WHY. Claude Code asks some questions where no hook hears them: the account picker after a login switch ("This session
// belongs to another account", the night of task 9a55bc0f), its confirm ("Continue this session as ...?"), and any picker a
// later Claude Code adds. Deskbar's permission cards only cover what the PermissionRequest hook hands over, so a session on
// one of these just goes silent, and every wake after it goes into an inbox nobody reads. ResumeLanding already notices a
// message that started no turn and names what the screen waits on in one line; the owner asked for more ("EVERY possible
// type of claude code question gets shown here ... so that nothing is stuck, ever", and picked "Card plus answer buttons"):
// the dialog's own words on the task, its answers as the question's buttons, and a click pressed in the session for them.
//
// WHAT A DIALOG LOOKS LIKE in `claude logs <short id>` (Claude Code 2.1.347, measured on IT-PC094 on 2026-12-14; emails
// replaced):
//
//     ▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔  This session belongs to another account
//
//       Started as    a@example.com
//       Logged in as  b@example.com (Org)
//
//       ❯ Exit Claude Code
//         Change login
//         Copy to b@example.com (Org) and continue
//         Continue, and don't ask again for a@example.com → b@example.com (Org)
//
//
//       enter to confirm · esc to exit
//
// and its confirm, with Go Back preselected:
//
//     ▔▔▔▔▔▔▔▔▔▔  Continue this session as b@example.com (Org)?
//
//       Continuing this conversation in a new account shares its history, including the files that Claude read, with that
//       account. Its organization's admins may be able to read it. ...
//
//         Continue
//       ❯ Go Back
//
//
//       enter to confirm · esc to cancel
//
// The screen is read as the rows the terminal shows (ScreenText, Deskbar task b3d41bb0): `claude logs` writes a full-width
// row (a rule, an option padded to the width) and the next one with no line break between, which is why the rule and the
// headline share a line above. Read line by line, a permission dialog's "❯ 1. Yes" and "2. No" came out on its question's
// line, and the cursor was looked for in the chat above instead.
//
// So a dialog is read as: the LAST line that starts with the cursor "❯ " followed by text; the options are the run of lines
// around it whose text starts in the cursor line's text column (two to the right of the cursor); a line indented further
// inside the run is a description or a wrapped line and is skipped; any other line ends the run. It counts as a dialog only
// with two options or more AND a footer within a few lines under the run that names a key ("enter to ...", "esc to ...").
// The footer is what keeps the idle prompt out: its input line also starts with "❯ ", but nothing under it says "esc to".
// Its text is the lines above the options up to the rule the dialog is drawn under (a run of ▔, ─ or ━, which the first
// line often shares with the headline, as above), at most TextLines of them, not counting the dashed rules (╌) a
// permission dialog draws around its command, which are dropped (see TextAbove).
//
// THE CLICK. The answer is pressed through a hidden attach (the app's ClaudeAttach, as ModeSwitch does): arrow keys move
// the cursor, and the screen is read again after every press rather than counting presses in advance, because a press
// sent too early is lost (ModeSwitch's measurements). Enter only once the cursor is on the answer picked.
public sealed record ScreenDialog(IReadOnlyList<string> Text, IReadOnlyList<string> Options, int Selected)
{
    /// <summary>The cursor Claude Code draws in front of the selected option (and in front of its prompt).</summary>
    public const string Cursor = "❯";

    /// <summary>The most lines of the dialog's own text kept above its options.</summary>
    public const int TextLines = 16;

    /// <summary>How many lines of the screen's end are looked at: a dialog is drawn at the bottom.</summary>
    const int Tail = 40;

    /// <summary>How far under the options its key footer may be (blank lines between them included).</summary>
    const int FooterReach = 5;

    /// <summary>A key, as a terminal sends it: the cursor up and down, and Enter.</summary>
    public const string Up = "\u001b[A", Down = "\u001b[B", Enter = "\r";

    /// <summary>Whether this is the account picker of a session started under another account.</summary>
    public bool OtherAccount => Text.Any(line => line.Contains(ResumeLanding.OtherAccount, StringComparison.Ordinal));

    /// <summary>The dialog at the bottom of `claude logs` output, none when the screen shows none (the idle prompt included).</summary>
    public static Maybe<ScreenDialog> Of(string screen)
    {
        // The screen's rows as the terminal shows them (ScreenText: a full-width row runs into the next one with no line break,
        // Deskbar task b3d41bb0). Blank rows are kept here (unlike ResumeLanding.PlainLines): they end a dialog's text and
        // its option run.
        var all = ScreenText.Rows(screen).ToList();
        var lines = all.Skip(Math.Max(0, all.Count - Tail)).ToList();
        var cursorAt = lines.FindLastIndex(line => line.TrimStart().StartsWith(Cursor + " ", StringComparison.Ordinal)
                                                   && line.TrimStart().Length > Cursor.Length + 1);
        if (cursorAt < 0) return Maybe<ScreenDialog>.None;
        var column = Indent(lines[cursorAt]) + Cursor.Length + 1;

        // The option run: up from the cursor line, then down, by the text column.
        var above = Run(Enumerable.Range(0, cursorAt).Reverse(), lines, column).Reverse().ToList();
        var below = Run(Enumerable.Range(cursorAt + 1, lines.Count - cursorAt - 1), lines, column).ToList();
        var options = above.Select(i => lines[i].Trim())
            .Append(lines[cursorAt].Trim()[(Cursor.Length + 1)..].Trim())
            .Concat(below.Select(i => lines[i].Trim()))
            .ToList();
        if (options.Count < 2) return Maybe<ScreenDialog>.None;

        var end = below.Count > 0 ? below[^1] : cursorAt;
        var footer = lines.Skip(end + 1).Take(FooterReach)
            .Any(line => line.Contains("esc to", StringComparison.OrdinalIgnoreCase) || line.Contains("enter to", StringComparison.OrdinalIgnoreCase));
        if (!footer) return Maybe<ScreenDialog>.None;

        var start = above.Count > 0 ? above[0] : cursorAt;
        return new ScreenDialog(TextAbove(lines, start), options, above.Count);
    }

    // The indexes of the option lines one way from the cursor line: a line whose text starts in `column` is an option, one
    // indented further is skipped (a description or a wrapped line), anything else (a blank, the dialog's text, its footer)
    // ends the run. Indexes of skipped lines are not returned.
    static IEnumerable<int> Run(IEnumerable<int> indexes, IReadOnlyList<string> lines, int column) =>
        indexes.TakeWhile(i => lines[i].Trim().Length > 0 && Indent(lines[i]) >= column && !lines[i].TrimStart().StartsWith(Cursor, StringComparison.Ordinal))
            .Where(i => Indent(lines[i]) == column);

    static int Indent(string line) => line.Length - line.TrimStart().Length;

    // The dialog's own lines above its options: up to the rule it is drawn under (whose line may carry the headline after
    // the rule), at most TextLines, with runs of blank lines folded into one and none at either end.
    //
    // A Bash permission dialog draws its command between two dashed rules (runs of ╌) and puts a bar (│) in front of each
    // line of the command and of a hook's message. Measured on IT-PC094 on 2026-12-15 (Deskbar task c13208cc), the card
    // quoted both as they were: each dashed rule became a line of 200 dashes that wrapped three times, the bars came out as
    // stray pipes, and the two rules used up the TextLines, so the "Bash command" headline above them was cut. The dashed
    // rules are dropped here (they separate parts of the dialog, they are not the rule it is drawn under, so the text goes
    // on past them and they do not count toward TextLines), and a leading bar is taken off its line.
    static IReadOnlyList<string> TextAbove(IReadOnlyList<string> lines, int optionsStart)
    {
        // Indexes, bottom up, of the lines up to the rule the dialog is drawn under, dashed rules included.
        var reach = Enumerable.Range(0, optionsStart).Reverse()
            .TakeWhile(i => !IsRule(lines[i].Trim()))
            .ToList();
        var taken = reach
            .Where(i => !IsDashedRule(lines[i].Trim()))
            .Take(TextLines)
            .Select(i => lines[i])
            .ToList();
        // The rule's own line, when the headline shares it ("▔▔▔▔  This session belongs to another account"), and only when
        // every line between it and the options was taken.
        var ruleAt = optionsStart - reach.Count - 1;
        var headline = taken.Count == reach.Count(i => !IsDashedRule(lines[i].Trim())) && ruleAt >= 0 && AfterRule(lines[ruleAt].Trim()) is { Length: > 0 } after
            ? new[] { after }
            : Array.Empty<string>();
        var text = headline.Concat(taken.AsEnumerable().Reverse().Select(line => Unbarred(line.Trim()))).ToList();
        return text
            .Where((line, i) => line.Length > 0 || (i > 0 && text[i - 1].Length > 0))
            .SkipWhile(line => line.Length == 0)
            .Reverse().SkipWhile(line => line.Length == 0).Reverse()
            .ToList();
    }

    static bool IsRule(string line) => line.Length >= 3 && RuleChars.Contains(line[0]) && line.Take(3).All(RuleChars.Contains);

    // What follows the rule on its line, kept only when it has words: a box's closing corner ("╭────╮") is not a headline.
    static string AfterRule(string line) =>
        IsRule(line) && new string(line.SkipWhile(RuleChars.Contains).ToArray()).Trim() is var rest && rest.Any(char.IsLetterOrDigit) ? rest : "";

    static readonly HashSet<char> RuleChars = ['▔', '─', '━', '═', '▁', '-', '╭', '╰', '┌', '└'];

    // A dashed rule inside a dialog, a line of nothing but dashes (╌ measured, its kin taken with it): it separates the
    // command from the rest and is dropped from the text (see TextAbove).
    static bool IsDashedRule(string line) => line.Length >= 3 && line.All(DashedChars.Contains);

    static readonly HashSet<char> DashedChars = ['╌', '╍', '┄', '┅', '┈', '┉'];

    // A line with the bar Claude Code draws in front of a quoted command or a hook's message ("│ cd ..."), without it.
    static string Unbarred(string line) => line.StartsWith('│') ? line[1..].Trim() : line;

    /// <summary>
    /// The key that moves the cursor one step toward option <paramref name="target"/>, none once it is there. Asked again
    /// after every press, from the screen as it is then (see the header).
    /// </summary>
    public Maybe<string> StepToward(int target) =>
        target == Selected ? Maybe<string>.None : target > Selected ? Down : Up;

    /// <summary>Whether <paramref name="other"/> is the same question: the same options in the same order (the cursor aside).</summary>
    public bool SameAs(ScreenDialog other) => Options.SequenceEqual(other.Options, StringComparer.Ordinal);

    /// <summary>How many lines of a screen cross the link to the client (ForWire): more than Of and ResumeLanding look at.</summary>
    public const int WireLines = 60;

    /// <summary>
    /// The end of `claude logs` output as a server sends it to the client (HostedActDone.Screen, Deskbar task a1580e20): the
    /// screen's rows as the terminal shows them (ScreenText, so no escape codes) and only the last WireLines of them kept,
    /// which is all Of and ResumeLanding.ScreenQuestion read.
    /// </summary>
    public static string ForWire(string screen)
    {
        // Rendered rows (ScreenText), so an older client that still splits on line breaks reads them right too.
        var lines = ScreenText.Rows(screen);
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - WireLines)));
    }
}

/// <summary>
/// The answer a person picked for a hosted session's dialog, as the ScreenPress act carries it to the server (Deskbar task
/// a1580e20): the option's place, and the dialog's options as the client read them, so the server presses only while the
/// same dialog is up (ScreenDialog.SameAs). In the act's Text: the place on the first line, then one option per line (an
/// option is one line of the screen, so it holds no line break).
/// </summary>
public sealed record ScreenPick(int Target, IReadOnlyList<string> Options)
{
    public string ActText() => string.Join("\n", Options.Prepend(Target.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>The pick in an act's Text; none when the text is not one (a place that is no number, or out of range).</summary>
    public static Maybe<ScreenPick> FromActText(string text)
    {
        var lines = text.Split('\n');
        return lines.Length >= 3
               && int.TryParse(lines[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var target)
               && target < lines.Length - 1
            ? new ScreenPick(target, lines.Skip(1).ToList())
            : Maybe<ScreenPick>.None;
    }

    /// <summary>Whether <paramref name="dialog"/> is the dialog this pick was made on (the same options, the cursor aside).</summary>
    public bool On(ScreenDialog dialog) => Options.SequenceEqual(dialog.Options, StringComparer.Ordinal);
}

/// <summary>
/// The task's question for a dialog only the screen shows (ScreenDialog), its buttons, and Deskbar's lines once it is
/// answered. The question is told apart from every other by its opening words, as McpQuestion's is.
/// </summary>
public static class ScreenQuestion
{
    /// <summary>The words every such question opens with.</summary>
    public const string Opening = "Claude Code waits on a question in the terminal";

    /// <summary>The most buttons a question takes (TaskBoard's AnswerOptions) and the longest one.</summary>
    public const int MaxOptions = 4, MaxLabel = 40;

    /// <summary>
    /// The buttons for the dialog's options, in its order: each option's words, cut to MaxLabel with an ellipsis, and
    /// numbered when cutting would make two alike (buttons must differ, in any case). None past MaxOptions options: the
    /// question then says to answer in the terminal.
    /// </summary>
    public static IReadOnlyList<string> Labels(ScreenDialog dialog)
    {
        if (dialog.Options.Count > MaxOptions) return [];
        var plain = dialog.Options.Select(option => Cut(option, MaxLabel)).ToList();
        return plain.Distinct(StringComparer.OrdinalIgnoreCase).Count() == plain.Count
            ? plain
            : dialog.Options.Select((option, i) => Cut($"{i + 1}. {option}", MaxLabel)).ToList();
    }

    static string Cut(string words, int most) => words.Length <= most ? words : words[..(most - 1)].TrimEnd() + "…";

    /// <summary>
    /// The question: what happened, the dialog's own words quoted, and what a click does. <paramref name="machine"/>: the
    /// server the session runs on, none for this PC.
    /// </summary>
    public static string Text(ScreenDialog dialog, Maybe<string> machine)
    {
        var where = machine.TryGetValue(out var server) ? $"on {server}" : "on this PC";
        var quote = string.Join("\n", dialog.Text.Concat([""]).Concat(dialog.Options.Select((option, i) => (i == dialog.Selected ? "❯ " : "  ") + option))
            .Select(line => line.Length == 0 ? ">" : "> " + line));
        var account = dialog.OtherAccount
            ? "\n\nContinuing as the account signed in now shares this conversation with it, and its organization's admins may be able to read it; Claude Code asks once more before it does."
            : "";
        var how = Labels(dialog).Count > 0
            ? "Pick an answer and Deskbar presses it in the session, or open the session (Open Claude) and answer it there."
            : "It has more answers than buttons fit, so open the session (Open Claude) and answer it there.";
        return $"{Opening} of this task's session {where}, so it has stopped and cannot read messages until it is answered. It says:\n\n{quote}{account}\n\n{how}";
    }

    /// <summary>Whether the question the task waits on now is one of these.</summary>
    public static bool Asks(TaskItem task) =>
        task is { IsOpen: true, Question.HasValue: true } && task.Question.Value.StartsWith(Opening, StringComparison.Ordinal);

    /// <summary>The option a click on <paramref name="label"/> picks, by its place among the buttons; none for other words.</summary>
    public static Maybe<int> Chosen(ScreenDialog dialog, string label) =>
        Labels(dialog).Select((words, i) => (words, i)).TryFirst(pair => pair.words == label).Map(pair => pair.i);

    /// <summary>Deskbar's line once the answer was pressed and the dialog went away.</summary>
    public static string Pressed(string option) => $"Deskbar picked \"{option}\" in the session's terminal; the question is gone from its screen.";

    /// <summary>Deskbar's line when the dialog had changed or gone by the time of the click: nothing was pressed.</summary>
    public const string Gone = "That question is no longer on the session's screen, so nothing was pressed.";

    /// <summary>Deskbar's line when the press could not be carried out; the session is left as it was, or as far as it got.</summary>
    public static string NotPressed(string why) => $"Deskbar could not press the answer in the session: {why} Open the session (Open Claude) and answer it there.";
}
