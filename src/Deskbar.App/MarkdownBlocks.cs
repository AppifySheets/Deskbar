using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// MARKDOWN FOR THE COMMENT THREADS, as a WPF FlowDocument. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md,
// "Comments" (a comment's text is markdown, rendered) and "Left to the builder" (which subset, and how; no WebView).
// No markdown package either (global constraints: no new NuGet package unless a task says so), so this is a small
// line-based reader of the subset Claude sessions and Petre actually write in a comment:
//
//   paragraphs        split by a blank line; a single newline inside one is a line break, as in a GitHub comment,
//                     because a session's comment is written line by line and joining its lines would lose that
//   **bold**, *italic*
//   `inline code`     nothing inside it is read as markdown. A span that is ONLY a path on a drive of this machine,
//                     `C:\x\start.cmd`, is a file link in the code look, like a markdown link to the file (task 3cb8e4e6,
//                     a user asked: a session writes a file either way, and only the link showed the file). A click shows
//                     the file by FileLink's plan and no longer copies; the right-click copies the path as written.
//                     A command (switches or arguments after a program), a share, a relative path or a "! " span stays
//                     code (FileLink.PathWritten).
//   ```fenced code``` kept line for line in a monospace block; the language word after the fence is dropped
//   [text](url)       and bare http(s) and file:/// addresses: links. Web addresses, and files and folders on a drive
//                     of this machine (task f9f25172, Petre: "when giving file links, they should be clickable too").
//                     A comment may come from a session, and a click must never run a program, so a file link opens
//                     only a document; any other file is shown in Explorer, never started (FileLink in Core has the
//                     rules and the reasons). A share, ms-settings: and every other scheme stay the text they were
//                     written as. An address with spaces goes in angle brackets, [page](<C:\My Files\a.html>), as
//                     markdown has it.
//   - item / * item   a bullet list; 1. item, a numbered list starting at its first number
//   # .. ###### title a heading: one line, semibold, with a little room above it. Every level looks the same, because
//                     the text is 11 or 12 points in a narrow column and sizes there would only jump about. Added
//                     2026-11-23 for task descriptions, which Petre writes as sections under "## ..." lines.
//   | a | b |          a table, as GitHub writes one (task 24813c78: a session's answer in the Inbox chat showed its
//   |---|--:|          table as rows of pipes). A header row, a dashes row with as many cells under it (a colon on the
//   | 1 | 2 |          left, right or both ends aligns the column), then every following line with a pipe in it, up to
//                     a blank line, a pipeless line or another block (TableOf has the details). Cells are read for inline markdown; "\|" is a pipe inside a cell. Columns share
//                     the width by how much text each holds, since a FlowDocument table cannot size a column to its
//                     content. Without the dashes row the lines are a paragraph, as on GitHub.
//   > quoted          a quote block (Deskbar task cd394cb8: a session's "here is the message for the network admin,
//   >                 ready to send" showed every line with its ">" in front, and the table and list inside it as rows
//   > - more          of pipes and dashes). Every consecutive line starting with ">" (up to three spaces before it)
//                     belongs to it; the ">" and one space after it are dropped and what is left is read again as
//                     markdown, so a quote holds paragraphs, lists, tables, code and quotes of its own. It is drawn
//                     with a rule down its left edge and indented, as GitHub draws one. A line without ">" ends it:
//                     GitHub's "lazy" continuation (a bare line carrying on the quoted paragraph) is not read, since
//                     sessions mark every line and the plain line under a quote is far likelier their own words.
//                     The ">" needs a space, another ">" or the line's end after it, so ">=5 GB" stays a comparison,
//                     and quotes nest three deep at most (QuoteLine and QuoteDepthLimit have the reasons).
//
// TASK IDS (task 1789d0e3, Petre: "should give me clickable links"). Where the caller hands in the board's lookup
// (taskOf), a task named in plain text by its eight-character id, or its whole id, becomes a link that opens that task
// in its own window, so the page or chat it was read on stays where it is. Only ids the board knows exactly one task
// by; TaskMentions in Core has the rules. Ids in a link's text or in an address are left alone, and so are ids inside a
// longer code span (`deskbar task show 30a1e404` is a command to copy). A code span that is ONLY a task's id, `30a1e404`,
// is the task's link like a bare one (task 82a48eb6, Petre, with a manager reply listing tasks as `2fc63639` in
// backticks, none clickable: "always include links when referencing deskbar tasks"). Sessions put ids in backticks
// often, and the backticks were what kept 1789d0e3's links away from them.
//
// Anything else (an unclosed **, a "#tag" without its space) shows as the text it is, in a paragraph: a comment is never lost to a
// construct this does not know.
//
// COPY ON A CLICK (task b6af9445, Petre: "when there's a backticked or otherwise quoted command or something in the
// chat, hovering over it should show me copy of the entire command"). In a document from Render, three things copy
// their whole text when pressed, and say so in their hover text, "Click to copy": an `inline code` run, a fenced
// block (all its lines, as written), and words in straight or curly double quotes ("Pull and redeploy", a button a
// session names). The point is the WHOLE command: a long one wraps over two lines of a narrow bubble, and selecting
// it by dragging across the wrap was the chore. The copied text flashes for a moment so the press is seen to have
// done something, because WPF closes the hover text on a press, and a small note under the pointer says "Copied"
// (task f39f5db3, see "The note at the pointer" by Copyable).
//   A press, not a release, for the reason a link opens on one: in a read-only box the editor captures the mouse on
//   the press to start a selection, so the release never reaches the run. Taking the press means a drag that starts
//   on code does not select part of it; a drag from the plain text beside it still does, and the whole command is
//   what is wanted nearly every time.
//   A quote copies its words without the quote marks. It is read only when it holds no other markdown (no backtick,
//   star, bracket or "://"), so a quoted link or bold word keeps being what it was; it stays plain text to look at,
//   only the pointer and the hover text change. Inside a link's text nothing copies, so the link keeps its click.
//   InlinesOf (a task line's question and status line, a TextBlock) copies nothing: a press on a line picks the task.
//   The copy goes through `copy`, which tests hand in so they never touch Petre's clipboard; left null it is the
//   clipboard, and a busy clipboard is traced, never thrown.
//
// A link opens through `open`, which the window hands in; left null it opens the way `deskbar.cmd open` opens a link
// "as usual" (RemoteControl.Open's last branch): the shell hands it to the default browser, on the desktop in front
// (a file link goes by FileLink's plan instead, see OpenFile).
// That is the right branch here, because Petre clicked it on the desktop he is looking at; the background-workspace
// branch of `open` is for a session working somewhere else. The tasks panel and the task window hand in an opener that
// goes to the task's workspace first (task 26f15d70, TasksBoard.OpenLink), so a task's link opens among that task's
// windows; it then opens through this same default.
internal static class MarkdownBlocks
{
    /// <summary>The Tag of an inline code run, for the tests and the window's styling.</summary>
    internal const string CodeTag = "code";

    /// <summary>The Tag of a fenced code block's paragraph.</summary>
    internal const string CodeBlockTag = "code-block";

    /// <summary>The Tag of a heading's paragraph.</summary>
    internal const string HeadingTag = "heading";

    /// <summary>The Tag of a table, and of its header row group (the first row), for the tests and the window's styling.</summary>
    internal const string TableTag = "table";
    internal const string TableHeaderTag = "table-header";

    /// <summary>The Tag of a quote block's section (lines starting with "&gt;"), for the tests and the window's styling.</summary>
    internal const string QuoteBlockTag = "quote-block";

    /// <summary>The Tag of a double-quoted run's words (the quote marks are runs of their own beside it).</summary>
    internal const string QuoteTag = "quote";

    /// <summary>The Tag of a link made from a task id written in plain text (task 1789d0e3).</summary>
    internal const string TaskLinkTag = "task-link";

    /// <summary>What a copyable run, quote or code block says on hover.</summary>
    internal const string CopyHint = "Click to copy";

    static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Courier New");
    static readonly FontFamily TextFont = new("Segoe UI");
    static readonly Brush CodeFill = Frozen(Color.FromRgb(0x2A, 0x2C, 0x33));
    static readonly Brush LinkInk = Frozen(Color.FromRgb(0x7F, 0xB2, 0xFF));

    // The flash on a copied run or block: a muted green, light enough to read the text through on every dark surface.
    static readonly Brush CopiedFill = Frozen(Color.FromRgb(0x2E, 0x6B, 0x45));
    static readonly TimeSpan CopiedFlash = TimeSpan.FromMilliseconds(600);

    /// <summary>The note at the pointer after a copy (see "The note at the pointer").</summary>
    internal const string CopiedNote = "Copied";

    /// <summary>The note when the clipboard was busy and nothing was copied.</summary>
    internal const string NotCopiedNote = "Not copied: the clipboard is busy";

    // How long the note stands: long enough to read one word without looking for it, short enough to be gone before
    // the next thing is read.
    static readonly TimeSpan NoteTime = TimeSpan.FromMilliseconds(1200);

    // A table's grid lines and its header row's fill: white at low strength, so they show on every dark surface the
    // document lands on (a chat bubble, the tasks panel, a task window) without a colour of their own.
    static readonly Brush TableRule = Frozen(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF));
    static readonly Brush TableHeaderFill = Frozen(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));

    // A quote block's rule down its left edge: the same see-through white as a table's lines but stronger, since it is
    // one line standing alone rather than a grid, and it has to read as "this is quoted" at a glance.
    static readonly Brush QuoteRule = Frozen(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));

    // A quote line: up to three spaces, the ">", then a space (which belongs to the marker), another ">" (a nested
    // quote) or the end of the line; the rest is the quoted line, kept as written (a list item's indent or a code
    // line's spaces inside the quote survive). Stricter than GitHub, which also takes ">text": a session writes
    // ">=5 GB free" or ">90%" as a comparison far more often than a quote without its space, and reading it as a quote
    // would drop the ">" and turn the meaning round.
    static readonly Regex QuoteLine = new(@"^ {0,3}>(?: |(?=>)|$)(.*)$", RegexOptions.Compiled);

    // How deep quotes nest before a further ">" is left as text. Two levels is all a conversation quotes (a reply
    // quoting a quote); a pasted merge conflict's ">>>>>>> origin/main" would otherwise be seven sections, each
    // indented further, around two words.
    const int QuoteDepthLimit = 3;

    // A list item: a dash, star or plus then a space; or a number with a full stop or a bracket then a space.
    static readonly Regex Bullet = new(@"^\s*[-*+]\s+(.*)$", RegexOptions.Compiled);
    static readonly Regex Numbered = new(@"^\s*(\d{1,9})[.)]\s+(.*)$", RegexOptions.Compiled);

    // A heading: up to three spaces, one to six hashes, a space, then its text; trailing hashes (the closing kind,
    // "## Title ##") are dropped. "#tag" with no space is not a heading, as on GitHub.
    static readonly Regex Heading = new(@"^ {0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$", RegexOptions.Compiled);

    // A table's dashes row: cells of dashes, each with an optional colon at either end, parted by pipes. It must hold
    // a pipe somewhere (TableStarts checks), or a lone "---" (a rule under a line) would make a one-column table.
    static readonly Regex TableDashes = new(@"^\s*\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)*\|?\s*$", RegexOptions.Compiled);

    // A pipe that parts two cells: any pipe not escaped by a backslash.
    static readonly Regex CellSplit = new(@"(?<!\\)\|", RegexOptions.Compiled);

    // The inline constructs, tried left to right, the first match winning at each place: code first, so nothing
    // inside it is read; then bold before italic, so ** is not read as two empty italics; then links, then a bare
    // address. A bare address stops before closing punctuation, so the full stop ending a sentence is not in the link.
    // Last, a double-quoted phrase (straight or curly quotes) on one line, up to 200 characters, starting and ending on
    // a non-space, holding none of the other constructs' marks (see the header): it is the copyable kind.
    static readonly Regex Inline = new(
        @"(?<code>`[^`\n]+`)" +
        @"|(?<bold>\*\*(?=\S)(?<boldText>.+?)(?<=\S)\*\*)" +
        @"|(?<italic>\*(?=[^\s*])(?<italicText>.+?)(?<=[^\s*])\*)" +
        @"|(?<link>\[(?<linkText>[^\]\n]+)\]\((?:<(?<linkUrl>[^>\n]+)>|(?<linkUrl>[^)\s]+))\))" +
        @"|(?<bare>(?:https?://|file:///)[^\s<>()\[\]]*[^\s<>()\[\].,;:!?'""])" +
        @"|(?<quote>(?<open>[""\u201C])(?![^""\u201D\n]*://)(?<quoteText>[^\s""\u201C\u201D`*\[\]](?:[^""\u201C\u201D\n`*\[\]]{0,198}[^\s""\u201C\u201D`*\[\]])?)(?<close>[""\u201D]))",
        RegexOptions.Compiled);

    /// <summary>
    /// The comment as a document, ready for a read-only RichTextBox. <paramref name="open"/> is what a click on a link
    /// does; left null, the default browser opens it, or a file link's plan is followed (see the header).
    /// </summary>
    /// <remarks><paramref name="copy"/> is where a click on code or a quote puts its text (see the header); left null,
    /// the clipboard. <paramref name="note"/> is where the note that follows a copy goes ("Copied", or why not); left
    /// null, a small tooltip at the mouse pointer (see "The note at the pointer" in the header).</remarks>
    /// <param name="taskOf">The board's lookup for a task named by its id in the plain text (task 1789d0e3, see "Task
    /// ids" in the header): each id it knows becomes a link to that task. Left null, ids stay text.</param>
    /// <param name="openInNewWorkspace">The hover button on a web link (Deskbar task 05724df6, LinkWorkspaceButton): given
    /// the address and the handle of the window the link is shown in, opens it in a new workspace of its own. Left null,
    /// links have no such button.</param>
    public static FlowDocument Render(string markdown, Action<Uri>? open = null, Action<string>? copy = null,
        Action<string>? note = null, Func<string, Maybe<TaskItem>>? taskOf = null, Action<Uri, nint>? openInNewWorkspace = null,
        CommandRunner? run = null)
    {
        // A copy handed in by a caller (the tests) always succeeds; the clipboard can be busy (CopyToClipboard).
        var put = copy is null ? (Action<string, Action<string>>)CopyToClipboard : (text, done) => { copy(text); done(CopiedNote); };
        var tell = note is null ? (Action<TextElement, string>)ShowNote : (_, text) => note(text);
        var copier = new Copier(put, tell);
        // The same copier serves a link's "Copy link" (see LinkMenuOf), so the tests' copy sees that too.
        var reading = new Reading(open ?? Open, copier, copier, TaskOf: taskOf, NewWorkspace: openInNewWorkspace, Runner: run);
        var document = new FlowDocument { PagePadding = new Thickness(0), FontFamily = TextFont, TextAlignment = TextAlignment.Left };
        Blocks((markdown ?? "").Replace("\r\n", "\n").Split('\n'), reading).ToList().ForEach(document.Blocks.Add);
        return document;
    }

    /// <summary>
    /// One text's inline markdown alone (bold, italic, code, links, bare web addresses) as inlines for a TextBlock, with
    /// no block reading: a list marker or a heading's hashes stay the text they are, and a line break stays inside its
    /// run, so a TextBlock shows it exactly as it showed the plain text. For a task line's question and status line in
    /// the tasks window (task 08cdb052: "when asking for action, prs should have links, or artifacts; make that
    /// clickable"), where a session names the pull request to merge as [Deskbar #490](https://...) and the link has to
    /// be one click away. Links are web addresses and local files, as in a comment (see the header).
    /// </summary>
    /// <remarks><paramref name="taskOf"/> turns task ids in the text into links, as in Render.</remarks>
    public static IReadOnlyList<Inline> InlinesOf(string text, Action<Uri>? open = null, Func<string, Maybe<TaskItem>>? taskOf = null) =>
        // Nothing in a TextBlock copies on a press (see the header), but its links still offer "Copy link" on a
        // right-click, straight to the clipboard with the note at the pointer.
        Inlines(text ?? "", new Reading(open ?? Open, null, new Copier(CopyToClipboard, ShowNote), TaskOf: taskOf)).ToArray();

    // What a reading hands down to every construct: where a link's click goes, and where a copy goes. Copy is null
    // where nothing copies: in a TextBlock (InlinesOf) and inside a link's text (see the header). LinkCopy is where a
    // link's "Copy link" puts its address (task ed98ac02, see LinkMenuOf); it is never null, since every link has the
    // menu, in a TextBlock too. InLink is set while a
    // link's own text is read: a bare address there stays text, because WPF throws when a Hyperlink is placed anywhere
    // inside another one (task 7f151ba3, [https://...](https://...) closed the app); a task id there stays text for the
    // same reason. TaskOf is the board's lookup for a task id in plain text (task 1789d0e3); null, ids stay text.
    // NewWorkspace is the hover button's opener on a web link (task 05724df6, LinkWorkspaceButton); null, no button. Only
    // Render passes one: a TextBlock's links (InlinesOf, a task line) sit on a line whose press picks the task.
    sealed record Reading(Action<Uri> Open, Copier? Copy, Copier LinkCopy, bool InLink = false, Func<string, Maybe<TaskItem>>? TaskOf = null,
        Action<Uri, nint>? NewWorkspace = null, CommandRunner? Runner = null, int QuoteDepth = 0)
    {
        // Inside a quote block one level deeper (QuoteOf), so nesting stops at QuoteDepthLimit.
        public Reading InsideQuote => this with { QuoteDepth = QuoteDepth + 1 };

        // Whether a ">" line may still open a quote block here (see QuoteDepthLimit).
        public bool QuotesAllowed => QuoteDepth < QuoteDepthLimit;

        // Inside a link's text nothing is copied or run: a click there is the link's.
        public Reading InsideLink => this with { Copy = null, InLink = true, Runner = null };
    }

    // How a copyable part copies: Put places the text and then hands back the note to show, CopiedNote or why not (the
    // clipboard stayed busy). It can hand it back later: a clipboard another program holds is waited for without
    // blocking the window (ClipboardWait). Note tells the user, beside the part that was pressed (ShowNote, or the
    // tests' list).
    sealed record Copier(Action<string, Action<string>> Put, Action<TextElement, string> Note);

    // --- blocks --------------------------------------------------------------------------------------------------

    // The lines as blocks, read top to bottom. Each step takes one block's lines off the front and passes the rest on,
    // so the reader is a fold over the lines without an index to keep in step.
    static IEnumerable<Block> Blocks(IReadOnlyList<string> lines, Reading open)
    {
        var rest = lines;
        while (rest.Count > 0)
        {
            var (block, taken) = Next(rest, open);
            if (block is not null) yield return block;
            rest = rest.Skip(taken).ToArray();
        }
    }

    // The block starting at the first line, and how many lines it took. A blank line takes one line and makes nothing.
    static (Block? Block, int Taken) Next(IReadOnlyList<string> lines, Reading open)
    {
        var first = lines[0];
        if (string.IsNullOrWhiteSpace(first)) return (null, 1);
        if (first.TrimStart().StartsWith("```", StringComparison.Ordinal)) return Fenced(lines, open);
        if (Bullet.IsMatch(first)) return ListOf(lines, Bullet, TextMarkerStyle.Disc, open);
        if (Numbered.IsMatch(first)) return ListOf(lines, Numbered, TextMarkerStyle.Decimal, open);
        if (Heading.Match(first) is { Success: true } heading) return (HeadingOf(heading.Groups[1].Value, open), 1);
        if (TableStarts(lines, 0)) return TableOf(lines, open);
        if (open.QuotesAllowed && QuoteLine.IsMatch(first)) return QuoteOf(lines, open);

        // A paragraph runs to the next blank line, fence, list item, heading, quote or table. A table may follow its
        // introducing line directly, as GitHub allows, so the lead-in line is not read as the table's header.
        var taken = lines.TakeWhile((line, i) => i == 0 || !(EndsParagraph(line) || TableStarts(lines, i))).ToArray();
        return (ParagraphOf(taken, open), taken.Length);
    }

    static bool EndsParagraph(string line) =>
        string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("```", StringComparison.Ordinal) || Bullet.IsMatch(line) || Numbered.IsMatch(line)
        || Heading.IsMatch(line) || QuoteLine.IsMatch(line);

    // A quote block: every consecutive line starting with ">", the marker dropped, the rest read again as blocks of its
    // own (so a quote can hold a table, a list or another quote, which is the case task cd394cb8 showed). They go in a
    // Section with a rule down its left edge. The last inner block gives up its bottom margin, so the rule ends with the
    // text instead of a paragraph gap below it; the Section's own margin parts it from what follows. A quote of only
    // ">" lines quotes nothing and shows nothing, as on GitHub. Past QuoteDepthLimit the ">" lines are read as
    // paragraph text instead (Next checks the depth before calling this).
    static (Block, int) QuoteOf(IReadOnlyList<string> lines, Reading open)
    {
        var taken = lines.TakeWhile(line => QuoteLine.IsMatch(line)).ToArray();
        var inner = taken.Select(line => QuoteLine.Match(line).Groups[1].Value).ToArray();
        var section = new Section
        {
            Tag = QuoteBlockTag,
            BorderBrush = QuoteRule,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 0, 0, 0),
            Margin = new Thickness(0, 2, 0, 6),
        };
        Blocks(inner, open.InsideQuote).ToList().ForEach(section.Blocks.Add);
        if (section.Blocks.LastBlock is { } last) last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        return (section, taken.Length);
    }

    // Whether a table starts at line i: a line with a pipe, then a dashes row with as many cells (GitHub's rule; a
    // header of three cells over a dashes row of two is no table, and both stay the text they were).
    static bool TableStarts(IReadOnlyList<string> lines, int i) =>
        i + 1 < lines.Count && lines[i].Contains('|') && lines[i + 1].Contains('|') && TableDashes.IsMatch(lines[i + 1])
        && CellsOf(lines[i]).Count == CellsOf(lines[i + 1]).Count;

    // A row's cells: the outer pipes dropped, parted at every unescaped pipe, each trimmed, "\|" turned into a pipe.
    static IReadOnlyList<string> CellsOf(string line)
    {
        var row = line.Trim();
        if (row.StartsWith('|')) row = row[1..];
        if (row.EndsWith('|') && !row.EndsWith("\\|", StringComparison.Ordinal)) row = row[..^1];
        return CellSplit.Split(row).Select(cell => cell.Trim().Replace("\\|", "|")).ToArray();
    }

    // A table from its header row, its dashes row and the body rows after them: every following line with a pipe in
    // it, up to a blank line, a line with no pipe or the start of another block (a heading, a list item or a fence,
    // even one with a pipe in it). Upstream markdown would take a pipeless line as one more row; here it ends the
    // table, since a session's sentence right under its table is far likelier than a one-cell row. A body row with
    // fewer cells than the header is filled with empty ones; extra cells are dropped, as upstream. Each column's
    // alignment comes from the colons on its dashes, and its share of the width from the longest text SHOWN in it (a
    // link counts its words, not its address), held between 4 and 40 characters' worth so a one-word column is not
    // crushed and a long sentence does not take the whole table.
    static (Block, int) TableOf(IReadOnlyList<string> lines, Reading open)
    {
        var header = CellsOf(lines[0]);
        var alignments = CellsOf(lines[1]).Select(AlignmentOf).ToArray();
        var body = lines.Skip(2).TakeWhile(line => line.Contains('|') && !EndsParagraph(line)).ToArray();
        var rows = new[] { header }
            .Concat(body.Select(line => CellsOf(line).Concat(Enumerable.Repeat("", header.Count)).Take(header.Count).ToArray()))
            .Select(cells => cells.Select((text, column) => CellOf(text, alignments[column], open)).ToArray())
            .ToArray();

        var table = new Table
        {
            Tag = TableTag,
            CellSpacing = 0,
            BorderBrush = TableRule,
            BorderThickness = new Thickness(1, 1, 0, 0),
            Margin = new Thickness(0, 2, 0, 6),
        };
        // Each column's weight is its longest shown text, held between 4 and 40, and the weights are then made fractions
        // of one before they become star widths. The step matters: a FlowDocument table does NOT share its width out by
        // star weights the way a Grid does. It reads star values as percentages (TableParaClient.ValidateTableWidths in
        // WPF): up to a total of 100 it scales them to the width, but past 100 the column that crosses 100 is cut to
        // what is left and every column after it gets nothing and is drawn one pixel wide, wrapping one character per
        // line (Deskbar task 64e8044e: a five-column comparison in a task page's chat had weights 26, 40, 40, 35 and 40,
        // adding up to 181; it showed columns of 26%, 40% and 34%, then two of a pixel each, and rows thousands of
        // pixels tall). Measured in ChatStreamPanelTests: totals of 0.01 to 99 all lay out the same, 101 already takes
        // a percent off the last column.
        var weights = Enumerable.Range(0, header.Count)
            .Select(column => (double)Math.Clamp(rows.Max(row => ShownLength(row[column].Inlines)), 4, 40))
            .ToArray();
        var total = weights.Sum();
        weights
            .Select(weight => new TableColumn { Width = new GridLength(weight / total, GridUnitType.Star) })
            .ToList().ForEach(table.Columns.Add);

        // The header in semibold. Body cells set no weight of their own, so a document drawn semibold as a whole (a
        // question waiting on the user) keeps its table semibold too.
        rows[0].ToList().ForEach(cell => cell.FontWeight = FontWeights.SemiBold);
        var head = new TableRowGroup { Tag = TableHeaderTag, Background = TableHeaderFill };
        head.Rows.Add(RowOf(rows[0]));
        table.RowGroups.Add(head);
        var rest = new TableRowGroup();
        rows.Skip(1).ToList().ForEach(row => rest.Rows.Add(RowOf(row)));
        table.RowGroups.Add(rest);
        return (table, 2 + body.Length);
    }

    // One cell's text as a paragraph, read for inline markdown, aligned as its column.
    static Paragraph CellOf(string text, TextAlignment alignment, Reading open)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0), TextAlignment = alignment };
        Inlines(text, open).ToList().ForEach(paragraph.Inlines.Add);
        return paragraph;
    }

    // How many characters the inlines show: runs counted, spans (bold, italic, links) walked into.
    static int ShownLength(IEnumerable<Inline> inlines) =>
        inlines.Sum(inline => inline switch
        {
            Run run => run.Text.Length,
            Span span => ShownLength(span.Inlines),
            _ => 0,
        });

    // One row of cells, each with the grid line on its right and bottom (the table draws the top and left ones, so no
    // line is doubled).
    static TableRow RowOf(IReadOnlyList<Paragraph> cells)
    {
        var row = new TableRow();
        cells.ToList().ForEach(paragraph => row.Cells.Add(new TableCell(paragraph)
        {
            BorderBrush = TableRule,
            BorderThickness = new Thickness(0, 0, 1, 1),
            Padding = new Thickness(6, 2, 6, 2),
        }));
        return row;
    }

    // ":--" or "---" is left, "--:" right and ":-:" centre.
    static TextAlignment AlignmentOf(string dashes) =>
        (dashes.StartsWith(':'), dashes.EndsWith(':')) switch
        {
            (true, true) => TextAlignment.Center,
            (false, true) => TextAlignment.Right,
            _ => TextAlignment.Left,
        };

    // A heading's one line, read for inline markdown like any other, in semibold with room above it to set it off
    // from the section before. No size of its own: it takes the document's, which the caller sets.
    static Paragraph HeadingOf(string text, Reading open)
    {
        var paragraph = new Paragraph { Tag = HeadingTag, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 2) };
        Inlines(text.TrimEnd(), open).ToList().ForEach(paragraph.Inlines.Add);
        return paragraph;
    }

    // Lines joined by line breaks, each read for inline markdown.
    static Paragraph ParagraphOf(IReadOnlyList<string> lines, Reading open)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
        lines.Select((line, i) => (line, i)).ToList().ForEach(x =>
        {
            if (x.i > 0) paragraph.Inlines.Add(new LineBreak());
            Inlines(x.line.TrimEnd(), open).ToList().ForEach(paragraph.Inlines.Add);
            // A line written for Claude Code's prompt, "! cd x && dotnet test", ends with the Run button (Deskbar task
            // 5b367f87, CommandRun.OfBangLine): it runs in Git Bash, as Claude Code would run it.
            if (open.Runner is { } runner)
                CommandRun.OfBangLine(x.line).Tap(run => paragraph.Inlines.AddRange(RunButtons(run, runner, open.LinkCopy)));
        });
        return paragraph;
    }

    // A fenced block, from its opening fence to the closing one (or to the end, when the comment forgot to close it).
    // Its lines are kept exactly, leading spaces included, and read for nothing.
    static (Block, int) Fenced(IReadOnlyList<string> lines, Reading open)
    {
        var body = lines.Skip(1).TakeWhile(line => !line.TrimStart().StartsWith("```", StringComparison.Ordinal)).ToArray();
        var closed = body.Length + 1 < lines.Count;
        var code = new Paragraph
        {
            Tag = CodeBlockTag,
            FontFamily = CodeFont,
            Background = CodeFill,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 2, 0, 6),
        };
        // A block in a shell's language, or in none, is a command: the Run button after its last line (Deskbar task
        // 5b367f87, CommandRun.OfFence). A block of json, C# or any other language is not, and has none. The run is
        // worked out once from the WHOLE body, so a folded block (below) runs and copies everything it holds.
        var run = open.Runner is { } runner ? CommandRun.OfFence(lines[0], body).Map(r => (Run: r, Runner: runner)) : Maybe<(CommandToRun Run, CommandRunner Runner)>.None;
        // A long block shows its first FoldedCodeLines lines and "Show all" (see FoldedCodeLines); a short one all of them.
        FillCode(code, body, body.Length > FoldedCodeLines + 1, run, open.LinkCopy);
        // The whole block copies, its lines joined as Windows joins lines, so a script pastes as it was written.
        if (open.Copy is { } copy && body.Length > 0) Copyable(code, string.Join(Environment.NewLine, body), copy);
        return (code, body.Length + (closed ? 2 : 1));
    }

    // A LONG CODE BLOCK IS FOLDED (Deskbar task 8c355016, Petre, of the merge loop card on a project assistant's page, a
    // 30-line script under its Run here: "show only first 5 lines and hide the rest under show all, i don't actually need
    // to see the script"). Any fenced block longer than FoldedCodeLines + 1 lines shows its first FoldedCodeLines, then a
    // "Show all (N more lines)" toggle on the next line, with the Run buttons after it, so they stay one glance from the
    // top. A block one line over the limit shows whole: hiding one line behind a line-tall toggle saves nothing.
    //   The rule is for every block, not only the merge loop's, because the reason holds for all of them: what a script
    //   says is read on the Run button's hover text (RunHover, the whole command) or after "Show all", and a press on the
    //   block still copies all of it. Folding changes only what is drawn.
    //   "Show all" opens the block in place, for as long as the page is not drawn again: a redraw builds the document anew
    //   and the block comes back folded, which is the state Petre asked for. (A bubble's own 40-line guard, FullBubble,
    //   remembers its opening across redraws; a code block inside it has no id of its own to remember by.)
    //   The toggle takes its press, so the block's copy-on-press does not copy as well.

    /// <summary>How many lines of a long fenced block show until "Show all" is pressed (Deskbar task 8c355016).</summary>
    internal const int FoldedCodeLines = 5;

    /// <summary>The Tag of a folded code block's "Show all" toggle, for the tests to find it.</summary>
    internal const string ShowAllCodeTag = "show-all-code";

    // The block's lines (all, or the first FoldedCodeLines and the toggle when folded), then its Run buttons, if any.
    static void FillCode(Paragraph code, IReadOnlyList<string> body, bool folded,
        Maybe<(CommandToRun Run, CommandRunner Runner)> run, Copier note)
    {
        code.Inlines.Clear();
        var shown = folded ? body.Take(FoldedCodeLines).ToArray() : body;
        shown.Select((line, i) => (line, i)).ToList().ForEach(x =>
        {
            if (x.i > 0) code.Inlines.Add(new LineBreak());
            code.Inlines.Add(new Run(x.line));
        });
        if (folded)
        {
            code.Inlines.Add(new LineBreak());
            code.Inlines.Add(ShowAllCode(body.Count - FoldedCodeLines, () => FillCode(code, body, false, run, note)));
        }
        run.Tap(r => code.Inlines.AddRange(RunButtons(r.Run, r.Runner, note)));
    }

    // The "Show all (N more lines)" toggle under a folded block: link-coloured words in the text font, opening the block on a press.
    static InlineUIContainer ShowAllCode(int hidden, Action open)
    {
        var words = new System.Windows.Controls.TextBlock
        {
            Tag = ShowAllCodeTag,
            Text = $"Show all ({hidden} more line{(hidden == 1 ? "" : "s")})",
            Foreground = LinkInk,
            FontFamily = TextFont,
            FontSize = 11.5,
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            ToolTip = "Show the whole block",
        };
        words.MouseEnter += (_, _) => words.TextDecorations = TextDecorations.Underline;
        words.MouseLeave += (_, _) => words.TextDecorations = null;
        words.MouseLeftButtonDown += (_, e) =>
        {
            // Taken, so the block's copy-on-press (Copyable) and the box's selection do not see it.
            e.Handled = true;
            ClickTrace.Write("Show all (code block): opened");
            open();
        };
        return new InlineUIContainer(words) { BaselineAlignment = BaselineAlignment.Center };
    }

    // Consecutive items of one kind of list. An indented line that is not an item continues the item above it, after
    // a line break, so a wrapped item stays one item.
    static (Block, int) ListOf(IReadOnlyList<string> lines, Regex item, TextMarkerStyle marker, Reading open)
    {
        var taken = lines.TakeWhile((line, i) => i == 0 || item.IsMatch(line) || (line.StartsWith(' ') && !string.IsNullOrWhiteSpace(line) && !EndsParagraph(line))).ToArray();
        var items = taken.Aggregate(new List<List<string>>(), (all, line) =>
        {
            var match = item.Match(line);
            if (match.Success) all.Add([match.Groups[match.Groups.Count - 1].Value]);
            else all[^1].Add(line.Trim());
            return all;
        });
        var list = new List { MarkerStyle = marker, Margin = new Thickness(0, 0, 0, 4), Padding = new Thickness(18, 0, 0, 0) };
        if (marker == TextMarkerStyle.Decimal && int.TryParse(Numbered.Match(lines[0]).Groups[1].Value, out var start)) list.StartIndex = start;
        items.ForEach(lines0 =>
        {
            var paragraph = ParagraphOf(lines0, open);
            paragraph.Margin = new Thickness(0);
            list.ListItems.Add(new ListItem(paragraph));
        });
        return (list, taken.Length);
    }

    // --- inlines -------------------------------------------------------------------------------------------------

    // The text between matches is plain; each match becomes its construct, bold and italic read again inside. `before` and
    // `after` are the text around a bold or italic part, so a link in it is read against the whole sentence.
    static IEnumerable<Inline> Inlines(string text, Reading open, string before = "", string after = "")
    {
        var at = 0;
        foreach (Match match in Inline.Matches(text))
        {
            if (match.Index > at) foreach (var plain in Plain(text[at..match.Index], open)) yield return plain;
            yield return Construct(match, open, GitHubNames.TextBefore(before + text, before.Length + match.Index),
                GitHubNames.TextAfter(text + after, match.Index + match.Length));
            at = match.Index + match.Length;
        }
        if (at < text.Length) foreach (var plain in Plain(text[at..], open)) yield return plain;
    }

    // Plain text between the constructs: a run, except that a task named by its id becomes a link to it (task
    // 1789d0e3, see "Task ids" in the header). Nothing is looked up inside a link's own text (a Hyperlink inside a
    // Hyperlink throws) or when the caller gave no lookup.
    static IEnumerable<Inline> Plain(string text, Reading open)
    {
        if (open.TaskOf is not { } taskOf || open.InLink)
        {
            yield return new Run(text);
            yield break;
        }
        var at = 0;
        foreach (var found in TaskMentions.In(text, taskOf))
        {
            if (found.Start > at) yield return new Run(text[at..found.Start]);
            yield return TaskLinkOf(text.Substring(found.Start, found.Length), found.Task, open);
            at = found.Start + found.Length;
        }
        if (at < text.Length) yield return new Run(text[at..]);
    }

    // The task a code span's whole text names, with the id as written; null when the span holds anything besides one id,
    // the id names no task or several, there is no lookup, or the span sits in a link's text (no link inside a link).
    static (string Written, TaskItem Task)? TaskNamedWhole(string text, Reading open) =>
        open.TaskOf is { } taskOf && !open.InLink
        && TaskMentions.In(text, taskOf) is [{ Start: 0 } found] && found.Length == text.Length
            ? (text, found.Task)
            : null;

    // A task id as a link: the id as written, the task's web link behind it (TaskLink.Web, which every opener reads as
    // "open this task in its own window", TasksBoard.OpenLink), and the task's title on hover, so Petre sees which task
    // it is before he clicks. Tagged, for the tests.
    // Its "Copy link" copies the markdown link, [Deskbar task 30a1e404](https://...), as every other "Copy link" on a
    // task does (TaskLinkClipboard).
    static Hyperlink TaskLinkOf(string written, TaskItem task, Reading reading)
    {
        var link = Link([new Run(written)], new Uri(TaskLink.Web(task.Id)), reading, TaskLink.Markdown(task.Id));
        link.ToolTip = task.Title.Split('\n')[0].Trim();
        link.Tag = TaskLinkTag;
        return link;
    }

    // A path written as code, as a link to the file: the text keeps the code look (the runs inside a link are not copyable,
    // the click is the link's) and the link's underline, which is always on so the link is not told by colour alone. A
    // click goes the way a file link's does (Open, FileLink.Plan): nothing is started. Right-click: "Copy link" puts
    // the path as written on the clipboard. No "Run in a terminal" here, though other code has it: the run goes to Git
    // Bash, which reads a path's backslashes as escapes, so the item could not work on a path.
    static Hyperlink PathLinkOf(string written, string path, Reading reading)
    {
        var code = new Run(written) { Tag = CodeTag, FontFamily = CodeFont, Background = CodeFill };
        var link = Link([code], new Uri(path), reading, written);
        link.TextDecorations = TextDecorations.Underline;
        return link;
    }

    // `before` and `after` are the text around the match, which a link's words are read against (GitHubNames.LinkText).
    static Inline Construct(Match match, Reading open, string before, string after)
    {
        if (match.Groups["code"].Success)
        {
            // A code span that is nothing but a task's id is that task's link, drawn like a bare id (task 82a48eb6, see
            // "Task ids" in the header). Anything more in the span, a command naming an id, stays code to copy.
            if (TaskNamedWhole(match.Value[1..^1].Trim(), open) is { } named) return TaskLinkOf(named.Written, named.Task, open);
            // A span that is nothing but a path on a drive of this machine is a file link in the code look (task 3cb8e4e6,
            // see "inline code" in the header). A "! " span or a command with switches is no path (PathWritten), and
            // inside a link's text no link is made, as for a task id.
            if (!open.InLink && FileLink.PathWritten(match.Value[1..^1]).TryGetValue(out var path))
                return PathLinkOf(match.Value[1..^1].Trim(), path, open);
            var code = new Run(match.Value[1..^1]) { Tag = CodeTag, FontFamily = CodeFont, Background = CodeFill };
            if (open.Copy is { } copy) Copyable(code, code.Text, copy);
            if (open.Runner is not { } runner) return code;
            // Backticked text with a Runner (Deskbar task 5b367f87): a "! " span is a command for Claude Code's prompt, so
            // it gets the Run button as a "! " line does; any other span gets "Run in a terminal" on its right-click only,
            // since most backticks hold a file name or a word, not a command (Petre's choice 1, A).
            var command = CommandRun.OfCode(code.Text);
            if (CommandRun.OfBangLine(code.Text).HasValue)
                return new Span().With([code, .. RunButtons(command, runner, open.LinkCopy)]);
            CodeMenu(code, command, runner, open.LinkCopy);
            return code;
        }
        if (match.Groups["quote"].Success)
            return QuoteOf(match, open.Copy);
        if (match.Groups["bold"].Success)
            return new Bold().With(Inlines(match.Groups["boldText"].Value, open, before, after));
        if (match.Groups["italic"].Success)
            return new Italic().With(Inlines(match.Groups["italicText"].Value, open, before, after));
        // Inside a link's text no second link is made (see Reading): a bracketed link there cannot match, since its text
        // holds no ], but a bare address can, and it stays the text it is, underlined by the link around it.
        if (match.Groups["link"].Success)
            return Address(match.Groups["linkUrl"].Value) is { } uri && !open.InLink
                // A link to a GitHub thread always says whether that is an issue or a PR (Deskbar task d7fe85a5).
                ? Link(Inlines(GitHubNames.LinkText(match.Groups["linkText"].Value, match.Groups["linkUrl"].Value, before, after), open.InsideLink), uri, open)
                : new Run(match.Value);
        return Address(match.Value) is { } bare && !open.InLink ? Link([new Run(match.Value)], bare, open) : new Run(match.Value);
    }

    // A quoted phrase: its marks as plain text either side of its words, the words copyable on their own. Where nothing
    // copies (a TextBlock, a link's text) it is the text it was written as.
    static Inline QuoteOf(Match match, Copier? copy)
    {
        if (copy is null) return new Run(match.Value);
        var words = new Run(match.Groups["quoteText"].Value) { Tag = QuoteTag };
        Copyable(words, words.Text, copy);
        return new Span().With([new Run(match.Groups["open"].Value), words, new Run(match.Groups["close"].Value)]);
    }

    // Makes a run or a block copy `text` when pressed: the hand pointer and "Click to copy" on hover, the press taken
    // (so neither the editor's selection nor the bubble under it sees it), and a short flash of the copied part. The
    // flash puts back whatever background the part had at the press, so a restyle after Render (InboxMarks gives code
    // its own chip) survives it.
    static void Copyable(TextElement element, string text, Copier copy)
    {
        element.Cursor = System.Windows.Input.Cursors.Hand;
        element.ToolTip = CopyHint;
        element.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            // A double-click's second press is the same copy again: taken, so it selects nothing, but not repeated.
            if (e.ClickCount > 1) return;
            // The flash and "Copied" only when the text got there; a busy clipboard says so instead of pretending.
            copy.Put(text, note =>
            {
                if (note == CopiedNote) Flash(element);
                copy.Note(element, note);
            });
        };
    }

    // THE RUN BUTTON BESIDE A COMMAND (Deskbar task 5b367f87; CommandRun in Core has the story, ClaudeTaskActions.RunCommand
    // the run). Drawn where the caller gave a CommandRunner: after a fenced block in a shell's language (or in none), after
    // a line that starts with "! " and after a backticked "! " span; other backticked text has "Run in a terminal" on its
    // right-click (CodeMenu). Until this, a click on a session's text never started a program (FileLink selects a file
    // in Explorer rather than run it). The button changes that on purpose and only here: the click is the approval, so its
    // hover text says the shell, the folder and the whole command first, and nothing asks again.
    //   It is a small green pill, as in the mockup Petre picked from, sitting in the text's line (an InlineUIContainer) so
    //   it wraps with it. The press is taken (so the block's own copy-on-press and the box's selection do not see it) and
    //   the run starts on the release; "Running in a new terminal" shows at the pointer, since the window opens on the
    //   task's workspace, which may not be the one in front.

    /// <summary>The Run button's tag, for the tests to find it.</summary>
    internal const string RunButtonTag = "run-command";

    /// <summary>The words on the Run button.</summary>
    internal const string RunText = "Run";

    /// <summary>The "Run here" button's tag, for the tests to find it.</summary>
    internal const string RunHereButtonTag = "run-command-here";

    /// <summary>The words on the button that runs a command with its output on the page (Deskbar task 385a564c).</summary>
    internal const string RunHereText = "Run here";

    /// <summary>The note at the pointer once a run on the page has been asked for.</summary>
    internal const string RunHereStartedNote = "Running: the output shows above the comment box";

    /// <summary>The item on backticked text's right-click that runs it.</summary>
    internal const string RunInTerminalText = "Run in a terminal";

    /// <summary>
    /// The item on the Run button's right-click for a hosted session's command (Deskbar task 3cd9ec44): the command runs
    /// on the server in a terminal here that logs in over SSH, so a prompt in it can be answered.
    /// </summary>
    internal const string RunOverSshText = "Run over SSH, in a terminal you can type into";

    /// <summary>The note at the pointer once a run has been asked for.</summary>
    internal const string RunStartedNote = "Running in a new terminal";

    // The longest command the hover text shows whole; a longer one is cut, its start being what says what it is.
    const int LongestShownCommand = 600;

    static readonly Brush RunFill = Frozen(Color.FromRgb(0x24, 0x39, 0x2D));
    static readonly Brush RunHoverFill = Frozen(Color.FromRgb(0x2E, 0x4D, 0x3A));
    static readonly Brush RunEdge = Frozen(Color.FromRgb(0x4F, 0x8F, 0x68));
    static readonly Brush RunInk = Frozen(Color.FromRgb(0xA6, 0xE3, 0xBD));
    static readonly Geometry RunArrow = FrozenGeometry("M0,0 L7,4 L0,8 Z");

    // RUN AND RUN HERE (Deskbar task 385a564c, Petre's "Two separate buttons"). Beside Run, which opens a terminal, stands
    // "Run here", which runs the command with no window and shows its output on the task's page as it comes (PageRuns has
    // the story). Both reply to the session the same way when the run ends. Run here is drawn only where the page can show
    // the run (the runner says so, CommandRunner.InPage: the task's own page) and never for a private command: its output
    // is kept nowhere, so the page would show only an exit code, and its point is the window that shows the secret once.
    // A HereOnly runner (the assistant's page, Deskbar task e9aff00f) draws Run here alone, and nothing for a private command.
    static Inline[] RunButtons(CommandToRun run, CommandRunner runner, Copier note) =>
        runner.HereOnly
            ? run.Private ? [] : [new Run(" "), RunButton(run with { InPage = true }, runner, note, RunHereText, RunHereButtonTag, RunHereStartedNote)]
        : runner.InPage && !run.Private
            ? [new Run(" "), RunButton(run, runner, note), new Run(" "),
                RunButton(run with { InPage = true }, runner, note, RunHereText, RunHereButtonTag, RunHereStartedNote)]
            : [new Run(" "), RunButton(run, runner, note)];

    static InlineUIContainer RunButton(CommandToRun run, CommandRunner runner, Copier note, string text = RunText,
        string tag = RunButtonTag, string started = RunStartedNote)
    {
        var face = new System.Windows.Controls.Border
        {
            Tag = tag,
            Background = RunFill,
            BorderBrush = RunEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 0, 8, 1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            // Set for real when it opens (ToolTipOpening): the folder and the shell are asked then, not at every redraw.
            ToolTip = text,
            Child = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Children =
                {
                    new System.Windows.Shapes.Path { Data = RunArrow, Fill = RunInk, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center },
                    new System.Windows.Controls.TextBlock { Text = text, Foreground = RunInk, FontSize = 11.5, FontFamily = TextFont, FontWeight = FontWeights.SemiBold },
                },
            },
        };
        var container = new InlineUIContainer(face) { BaselineAlignment = BaselineAlignment.Center };
        face.ToolTipOpening += (_, _) => face.ToolTip = RunHover(run, runner);
        face.MouseEnter += (_, _) => face.Background = RunHoverFill;
        face.MouseLeave += (_, _) => face.Background = RunFill;
        // A run starts on the release that follows a single press on the button itself: a double click's second press
        // disarms it, so one double click opens one terminal and posts one reply, and a press that began elsewhere and
        // slid onto the button runs nothing (code review).
        //   THE PRESS HOLDS THE MOUSE UNTIL ITS RELEASE (Deskbar task 385a564c, Petre: "pressing run usually does nothing
        //   the first time and i have to press again"). The button used to disarm on MouseLeave, and the release was
        //   wherever WPF found the pointer then. But the button sits in a chat that moves on its own: the page is held at
        //   its end (TasksWindow.KeepPlace), so any line that shows or goes below the button (a bubble's time and Settle
        //   on hover, ChatThread.Signing; a poll's update, ChatStreamPanel.Apply; the panel settling as it comes to the
        //   front with the very press) slides it out from under a still pointer, and a redraw can replace it outright.
        //   WPF re-checks what is under the pointer after every layout, so either gave the button a MouseLeave or the
        //   release to another element, and the press ran nothing and said nothing. The second press, with the page
        //   settled, worked. So the press captures the mouse: the release comes back to this button wherever the layout
        //   has put it, and no MouseLeave disarms it on the way. A capture lost before the release (the button replaced by
        //   a redraw, which takes it out of the tree, or another window taking the mouse) still runs the press it began
        //   with, once: a press on the button was the approval. A drag off the button before letting go no longer cancels;
        //   nothing about a run needs that, and it was the very thing that ate the click.
        var armed = false;
        void Fire(string how)
        {
            if (!armed) return;
            armed = false;
            ClickTrace.Write($"{text} button: {how}, running {run.Command.Length} characters in {run.Shell}");
            // Let go of the mouse before the run (it opens a terminal), so the panel is not left holding it. Its
            // LostMouseCapture comes back here with armed already false and does nothing.
            if (face.IsMouseCaptured) face.ReleaseMouseCapture();
            runner.Run(run);
            note.Note(container, started);
        }
        face.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            // 0 is a press made in code (the tests), not by the mouse: one press all the same.
            armed = e.ClickCount <= 1;
            // A capture can fail (a window not shown, as in the tests); the release then comes as it always did.
            var held = armed && face.CaptureMouse();
            ClickTrace.Write($"{text} button: press, click count {e.ClickCount}, {(armed ? "armed" : "not armed")}, mouse {(held ? "held" : "not held")}");
        };
        face.LostMouseCapture += (_, _) => Fire("capture lost before the release");
        // RUN OVER SSH ON THE RIGHT-CLICK (Deskbar task 3cd9ec44, Petre's "Both: mirror, SSH on right-click"). A left click
        // on a hosted session's command runs it on the server headless and mirrors its output here, read-only; this item
        // runs it there in an SSH terminal instead, which can be typed into. Offered only where it can run: the runner
        // describes such a run with no text when the task's session is on this PC (ClaudeTaskActions.DescribeRun).
        face.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            // Run here has no right-click: over SSH is a terminal, the very thing it does without.
            if (run.InPage) return;
            var overSsh = run with { OverSsh = true };
            if (runner.Describe(overSsh).Length == 0) return;
            var menu = OwnMenus.AtPointer(null);
            var item = new System.Windows.Controls.MenuItem { Header = RunOverSshText, ToolTip = RunHover(overSsh, runner) };
            item.Click += (_, _) =>
            {
                runner.Run(overSsh);
                note.Note(container, RunStartedNote);
            };
            menu.Items.Add(item);
            menu.PlacementTarget = OwnMenus.WindowUnderPointer();
            menu.IsOpen = true;
        };
        face.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            // A release with no press of its own (one that began elsewhere) is traced too, so a click that still runs
            // nothing says which half went missing.
            if (!armed) ClickTrace.Write($"{text} button: release with nothing armed");
            Fire("release");
        };
        return container;
    }

    // Backticked text that is not a "! " command: Copy and "Run in a terminal" on its right-click. The menu is made on the
    // right-click, not with the text, for the reason CopyLinkMenu gives; taken there, so the box's own Copy, Cut and Paste
    // do not show instead.
    static void CodeMenu(Run code, CommandToRun run, CommandRunner runner, Copier copy) =>
        code.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            var menu = OwnMenus.AtPointer(null);
            var copyItem = new System.Windows.Controls.MenuItem { Header = "Copy" };
            copyItem.Click += (_, _) => copy.Put(code.Text, note => copy.Note(code, note));
            var runItem = new System.Windows.Controls.MenuItem { Header = RunInTerminalText, ToolTip = RunHover(run, runner) };
            runItem.Click += (_, _) =>
            {
                runner.Run(run);
                copy.Note(code, RunStartedNote);
            };
            menu.Items.Add(copyItem);
            menu.Items.Add(runItem);
            menu.PlacementTarget = OwnMenus.WindowUnderPointer();
            menu.IsOpen = true;
        };

    // What a run will do, then the command itself, as the click approves it.
    static string RunHover(CommandToRun run, CommandRunner runner) =>
        runner.Describe(run) + "\n\n" + (run.Command.Length > LongestShownCommand ? run.Command[..LongestShownCommand] + "…" : run.Command);

    static Geometry FrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    // THE NOTE AT THE POINTER (task f39f5db3, Petre: "when copying on a click, say that it's been copied in a small note
    // near the mouse pointer"). The green flash alone was easy to miss on a long command, and the hover text "Click to
    // copy" closes on the press, so nothing said the copy had happened. The note is a ToolTip opened by hand, placed
    // the way hover text is (PlacementMode.Mouse: just under the pointer), so it has the app's tooltip look with nothing
    // to style, and OwnToolTips' class handlers lift it above the bar like any other hover text (task d4695a97: an
    // owner-less popup slides under the bar's once-a-second climb otherwise).
    //   One note per UI thread, reused: a second copy moves it to the new press and starts its time again, so two notes
    //   never stand at once. It is closed and reopened rather than left open, because a popup that is already open does
    //   not follow the pointer to the new press.
    //   It goes after NoteTime by itself. WPF's ToolTipService leaves a tooltip it did not open alone, so a move of the
    //   pointer does not close it early; that is fine for a note this short.
    [ThreadStatic] static System.Windows.Controls.ToolTip? pointerNote;
    [ThreadStatic] static System.Windows.Threading.DispatcherTimer? noteTimer;

    /// <summary>This thread's note, for the tests; null until the first copy here.</summary>
    internal static System.Windows.Controls.ToolTip? NoteOnThisThread => pointerNote;

    // The box the document sits in, so the popup opens on that window's screen and DPI. Null (a document not shown
    // anywhere) still opens at the pointer.
    // A box a redraw has already replaced (a "Copy link" picked from a menu that stayed open over a refresh) is no
    // longer shown, so the window under the pointer stands in for it.
    static void ShowNote(TextElement element, string text) =>
        ShowNoteAt(HostOf(element) is FrameworkElement { IsLoaded: true } host ? host : OwnMenus.WindowUnderPointer(), text,
            System.Windows.Controls.Primitives.PlacementMode.Mouse);

    /// <summary>
    /// The same note, by <paramref name="target"/> as <paramref name="placement"/> says: under a text box for a paste or
    /// copy that the clipboard refused (ClipboardWait), where the pointer may be anywhere, or at the pointer for a click.
    /// </summary>
    internal static void ShowNoteAt(UIElement? target, string text, System.Windows.Controls.Primitives.PlacementMode placement)
    {
        var tip = pointerNote ??= new System.Windows.Controls.ToolTip();
        var timer = noteTimer ??= NoteTimer(tip);
        tip.IsOpen = false;
        tip.Content = text;
        tip.Placement = placement;
        tip.PlacementTarget = target;
        tip.IsOpen = true;
        timer.Stop();
        timer.Start();
    }

    static System.Windows.Threading.DispatcherTimer NoteTimer(System.Windows.Controls.ToolTip tip)
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = NoteTime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            tip.IsOpen = false;
            // Let go of the box it last stood by, so a task window closed after a copy is not kept alive by the note.
            tip.PlacementTarget = null;
        };
        return timer;
    }

    // The control a document element is shown in: up the logical tree (run, paragraph, FlowDocument, RichTextBox) to the
    // first UIElement.
    static UIElement? HostOf(DependencyObject element) =>
        LogicalTreeHelper.GetParent(element) switch
        {
            UIElement host => host,
            null => null,
            var parent => HostOf(parent),
        };

    // A press during a flash (a double-click's second press) only restarts the running flash: saving the background
    // then would save the green, and the flash would put the green back for good.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextElement, System.Windows.Threading.DispatcherTimer> Flashing = new();

    static void Flash(TextElement element)
    {
        if (Flashing.TryGetValue(element, out var running))
        {
            running.Stop();
            running.Start();
            return;
        }
        var before = element.ReadLocalValue(TextElement.BackgroundProperty);
        element.Background = CopiedFill;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = CopiedFlash };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Flashing.Remove(element);
            if (before == DependencyProperty.UnsetValue) element.ClearValue(TextElement.BackgroundProperty);
            else element.SetValue(TextElement.BackgroundProperty, before);
        };
        Flashing.Add(element, timer);
        timer.Start();
    }

    // The clipboard is shared with every program and one can hold it open for a moment (rdpclip over remote desktop,
    // Deskbar-reports #21): the copy waits for it without blocking the window (ClipboardWait), and one that still fails
    // is traced and dropped rather than thrown on the UI thread (as TaskLinkClipboard does). Whether it got there
    // decides the note at the pointer.
    static void CopyToClipboard(string text, Action<string> done) =>
        ClipboardWait.WhenFree("copy from a comment",
            () => done(Result.Try(() => System.Windows.Clipboard.SetText(text))
                .TapError(error => ClickTrace.Write($"copy from a comment: {error}"))
                .IsSuccess ? CopiedNote : NotCopiedNote),
            holder => done(ClipboardWait.NotCopiedNote(holder)));

    // A hyperlink whose click goes to the opener. Click rather than RequestNavigate: there is no navigation host in a
    // RichTextBox, and Click is raised on a press in a read-only box with IsDocumentEnabled set.
    // `copied` is what "Copy link" puts on the clipboard; left null, the same text as the hover (see LinkMenuOf).
    static Hyperlink Link(IEnumerable<Inline> content, Uri uri, Reading reading, string? copied = null)
    {
        // The hover text is what the click goes to: a file's path as Windows writes it, an address as it is.
        var shown = FileLink.LocalPath(uri).GetValueOrDefault(uri.ToString());
        var link = new Hyperlink { NavigateUri = uri, ToolTip = shown, Foreground = LinkInk }.With(content);
        link.Click += (_, e) =>
        {
            e.Handled = true;
            reading.Open(uri);
        };
        // A web address is copied in its escaped form (AbsoluteUri), so one with a space or a non-Latin letter pastes
        // whole into a browser, a terminal or a markdown link; a file is copied as the path Windows writes, which is
        // what Explorer's address bar and a terminal take.
        // A task's link copies its markdown link whether it was written as a bare id (TaskLinkOf hands that in) or as a
        // markdown link to the task's address, so two links that look alike copy alike.
        var address = copied ?? TaskMarkdownOf(uri) ?? FileLink.LocalPath(uri).GetValueOrDefault(uri.AbsoluteUri);
        linkMenus.AddOrUpdate(link, () => CopyLinkMenu(link, address, reading.LinkCopy));
        // The hover button (task 05724df6) on a web address only: a file's program often reuses a window it already has,
        // so there may be no new window to put in the new workspace, and a task's link opens the task's own window.
        if (reading.NewWorkspace is { } newWorkspace && IsWebPage(uri)) LinkWorkspaceButton.Attach(link, uri, newWorkspace);
        link.ContextMenuOpening += (_, e) =>
        {
            // Taken here, on the link, before the event bubbles on to the box the text sits in: a read-only RichTextBox
            // would otherwise show its own Copy, Cut and Paste. A host that takes the right-click before any
            // ContextMenuOpening is raised (the tasks panel's line, on its PreviewMouseRightButtonUp) asks LinkAt and
            // calls OpenLinkMenu itself.
            e.Handled = true;
            OpenLinkMenu(link);
        };
        return link;
    }

    // A web page, not a task's address (which opens the task's window, not a browser).
    static bool IsWebPage(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !TaskLink.TaskIdOf(uri.OriginalString).HasValue;

    // The markdown link of a task's address ([Deskbar task 30a1e404](https://deskbar.app/task#...)), as TaskLinkClipboard
    // copies it; null for any other address. A link naming the task by a start of its id keeps the address as written.
    static string? TaskMarkdownOf(Uri uri) =>
        TaskLink.TaskIdOf(uri.OriginalString).Map(id => Guid.TryParse(id, out var whole)
            ? TaskLink.Markdown(whole)
            : $"[Deskbar task {id[..8]}]({uri.AbsoluteUri})").GetValueOrDefault();

    /// <summary>Opens the link's "Copy link" menu at the pointer, on the window under it (OwnMenus.AtPointer has why a
    /// menu needs that window). False for a hyperlink this file did not make.</summary>
    internal static bool OpenLinkMenu(Hyperlink link)
    {
        if (LinkMenuOf(link) is not { } menu) return false;
        menu.PlacementTarget = OwnMenus.WindowUnderPointer();
        menu.IsOpen = true;
        return true;
    }

    /// <summary>The link a mouse event's original source is part of: the source itself, or the hyperlink around the run
    /// that was hit. Null when the source is not inside a link.</summary>
    internal static Hyperlink? LinkAt(object? source) =>
        source switch
        {
            Hyperlink link => link,
            FrameworkContentElement element => LinkAt(element.Parent),
            _ => null,
        };

    // "COPY LINK" ON A RIGHT-CLICK (task ed98ac02, Petre, a screenshot of a right-click on a link in a chat bubble that
    // offered only Copy, Cut and Paste: "link right click should give me copy link"). Every link this file makes has it:
    // in a comment, a chat bubble, a task's description, and in a task line's question and status line (InlinesOf).
    // Copy there copied the SELECTION, and nothing was selected; the address itself could only be had from the hover
    // text, which cannot be copied, or by opening the link and copying it from the browser.
    //   What lands on the clipboard: a web address as AbsoluteUri, a file as its Windows path (the same text the hover
    //   shows), and a task id's link as its markdown link, as "Copy link" on a task line has it (TaskLinkClipboard).
    //   The copy says "Copied" at the pointer, like a click on code, or that the clipboard was busy.
    //   The menu is made the first time it is asked for, not with the link: a document is rendered again on every
    //   refresh of its window and holds many links, and nearly none is ever right-clicked (FloatingBar.LazyMenus has the
    //   same reasoning and its measurements). The table holds the maker only while the link lives.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Hyperlink, Func<System.Windows.Controls.ContextMenu>> linkMenus = new();

    /// <summary>The link's "Copy link" menu, the one a right-click opens; made on the first ask. Null for a hyperlink
    /// this file did not make. Internal for the tests, which ask the way the right-click does.</summary>
    internal static System.Windows.Controls.ContextMenu? LinkMenuOf(Hyperlink link) =>
        linkMenus.TryGetValue(link, out var make) ? make() : null;

    static System.Windows.Controls.ContextMenu CopyLinkMenu(Hyperlink link, string address, Copier copy)
    {
        // Its window is named each time it opens (in the ContextMenuOpening handler), not here.
        var menu = OwnMenus.AtPointer(null);
        var item = new System.Windows.Controls.MenuItem { Header = TaskLinkClipboard.CopyLinkText, ToolTip = address }.WithIcon(TaskMenuIcons.CopyLink);
        item.Click += (_, _) =>
        {
            copy.Put(address, note => copy.Note(link, note));
        };
        menu.Items.Add(item);
        // Once made it stays: the second right-click opens the same menu rather than building another.
        linkMenus.AddOrUpdate(link, () => menu);
        return menu;
    }

    // Only absolute http and https addresses, and files on a drive of this machine, are links (see the header).
    static Uri? Address(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || FileLink.LocalPath(uri).HasValue) ? uri : null;

    static T With<T>(this T span, IEnumerable<Inline> inlines) where T : Span
    {
        inlines.ToList().ForEach(span.Inlines.Add);
        return span;
    }

    // The default opener: the shell hands a web address to the default browser, and a file link goes by its plan.
    // Internal for TasksBoard.OpenLink, which opens a task's link through it once it has gone to the task's workspace.
    internal static void Open(Uri uri) =>
        FileLink.LocalPath(uri).Match(OpenFile, () => Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }, uri.ToString()));

    // A file link's click, by FileLink.Plan: a document opens in its own program; a folder opens in Explorer; any
    // other file is selected in Explorer and never started; a path that is gone opens the nearest folder above it.
    // Explorer gets the path in quotes, which a path cannot contain (FileLink.LocalPath refuses one that does).
    static void OpenFile(string path)
    {
        var (action, target) = FileLink.Plan(path, System.IO.File.Exists, System.IO.Directory.Exists);
        if (action == FileLinkAction.Nothing) ClickTrace.Write($"tasks window: nothing to open at {path}");
        else Start(action switch
        {
            FileLinkAction.Open => new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true },
            FileLinkAction.Reveal => new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{target}\""),
            _ => new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\""),
        }, target);
    }

    // A refusal (no browser registered, no program for the type) is traced, never thrown: a click on a comment must
    // not take the app down.
    static void Start(System.Diagnostics.ProcessStartInfo start, string what)
    {
        try
        {
            System.Diagnostics.Process.Start(start)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ClickTrace.Write($"tasks window: could not open {what}: {e.Message}");
        }
    }

    static Brush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(Theme.Paint(colour));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// What a command's Run button in rendered markdown does (Deskbar task 5b367f87, MarkdownBlocks.RunButton): runs the
/// command for the task the text belongs to, and says, for the button's hover text, how it will run (the shell, the
/// folder, where the output goes).
/// </summary>
/// <paramref name="InPage"/>: the text is on the task's own page, which shows a run there (PageRuns), so a command also gets
/// "Run here" beside Run (Deskbar task 385a564c).
/// <param name="HereOnly">Deskbar task e9aff00f: Run here alone, no Run. The assistant's page (its merge loop card) has no
/// task whose workspace a terminal could open on, so only the run on the page is offered there.</param>
internal sealed record CommandRunner(Action<CommandToRun> Run, Func<CommandToRun, string> Describe, bool InPage = false, bool HereOnly = false);
