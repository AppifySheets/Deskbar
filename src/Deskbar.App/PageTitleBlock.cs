using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Deskbar.App;

/// <summary>
/// A task page's title, folded to <see cref="FoldedLines"/> lines with "…" at the end of the last one, and unfolded by a
/// click (task e487e2e6; the owner, on a page whose dictated title filled nine lines: "this top bar is taking too much
/// space sometimes"; his pick was "at most 2 lines and ends with …, a click shows all of it, a second click folds it").
/// </summary>
/// <remarks>
/// WPF's TextBlock has no MaxLines, so the cut is a height: the caller gives <see cref="Block"/> a LineHeight with
/// LineStackingStrategy.BlockLineHeight (every line exactly that tall, whatever fonts the glyphs fall back to, which a
/// Georgian or mixed title does) and TextTrimming.CharacterEllipsis. A TextBlock draws the ellipsis only when its
/// measure is given a height that cuts the text, and a MaxHeight set from outside would not tell whether the title is
/// cut at all. TextBlock.MeasureOverride is sealed, so this is a Decorator round the block that measures it twice: once
/// with all the height, which says whether the text needs more than the folded lines (<see cref="IsCut"/>), and, when
/// it does and the title is folded, again with the folded height, which is the measure the block then draws with. A
/// title that fits in the folded lines is measured once and is the plain TextBlock it was. The block keeps the title's
/// tag and automation name (the whole title, folded or not), so what reads the page finds it where it was.
/// <para>
/// THE TITLE FLOWS AROUND THE PAGE'S BUTTONS (task 5046fbdb; the owner, on a page whose long title wrapped in a narrow
/// column beside the header's buttons with nothing under them: "long title, space not utilized correctly", then "c",
/// option C of https://claude.ai/artifact/3Uyh8j47h4bgD6CtNRcHEK). The header (<see cref="PageHeadFlow"/>) tells the
/// block, through <see cref="Fit"/>, how much room its first line has between the state tile and the buttons. A title
/// that fits there, or whose first word does not, stays the plain one-run block it always was, in that column. A longer
/// one is laid out over the header's full width: a spacer as wide as the back arrow and the tile, the words that fit
/// beside the buttons, a line break, and the rest, which wraps at full width under the tile and the buttons, the way
/// text runs around a picture. It is still one TextBlock, so the two-line fold above counts its lines as before (the
/// first one beside the buttons, the second at full width) and a click anywhere on it folds or unfolds it. Its Text
/// then holds the spacer and the break too, so <see cref="Title"/> is the whole title for whatever reads it.
/// </para>
/// </remarks>
internal sealed class PageTitleBlock : Decorator
{
    /// <summary>The lines a folded title shows.</summary>
    internal const int FoldedLines = 2;

    // A little less than the room measured for the first line, so a rounding difference between FormattedText (which
    // finds the break) and the TextBlock (which draws it) cannot push the last word under the buttons.
    const double FirstLineSlack = 2;

    readonly string title;
    bool folded = true;
    bool cut;
    // The layout Fit last chose: the spacer's width and the words before the break, or nulls while the title is one run.
    double? indent;
    string? firstLine;

    internal PageTitleBlock(TextBlock block)
    {
        Child = block;
        title = block.Text;
        AutomationProperties.SetName(block, title);
        block.MouseLeftButtonDown += OnBlockPressed;
    }

    /// <summary>The text block that holds the title.</summary>
    internal TextBlock Block => (TextBlock)Child;

    /// <summary>The whole title, whatever the block's runs are (see the remarks: a flowing title's Text has a break in it).</summary>
    internal string Title => title;

    /// <summary>Whether the title flows around the header's buttons now (its first line beside them, the rest under them).</summary>
    internal bool Flows => firstLine is not null;

    /// <summary>
    /// Lays the title out for a header whose first line has <paramref name="firstLineRoom"/> DIP between the tile and the
    /// buttons, and whose later lines start <paramref name="indent"/> DIP left of where that first line starts. Returns
    /// whether the title flows (laid out over the header's full width) or stays in the column beside the buttons. Called
    /// by <see cref="PageHeadFlow"/> on every measure; the runs are rebuilt only when the break moves.
    /// </summary>
    internal bool Fit(double indent, double firstLineRoom)
    {
        var block = Block;
        // The decorator's own right margin keeps the title off the buttons, so it comes off the room too.
        var room = firstLineRoom - Margin.Right - FirstLineSlack;
        var words = title.Split(' ');
        // The longest run of whole words, from the start, that fits the room on one line. A binary search: the width only
        // grows as words are added, and a dictated title can run to a hundred words.
        var (low, high) = (0, words.Length);
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (WidthOf(string.Join(' ', words.Take(mid))) <= room) low = mid;
            else high = mid - 1;
        }
        // All of it fits beside the buttons, or not even its first word does (a long link): one run, in the column.
        if (low == words.Length || low == 0)
        {
            if (firstLine is not null)
            {
                block.Text = title;
                // The header measures this decorator right after Fit, maybe at the same size: dirty, so it measures again.
                InvalidateMeasure();
            }
            (this.indent, firstLine) = (null, null);
            return false;
        }
        var head = string.Join(' ', words.Take(low));
        if (head == firstLine && indent == this.indent) return true;
        (this.indent, firstLine) = (indent, head);
        block.Inlines.Clear();
        // The spacer keeps the first line clear of the back arrow and the tile; a zero-height box sits on the baseline and
        // leaves the line's height to LineHeight.
        block.Inlines.Add(new InlineUIContainer(new Border { Width = Math.Max(0, indent), Height = 0 }));
        block.Inlines.Add(new Run(head));
        block.Inlines.Add(new LineBreak());
        // Trimmed: a dictated title's blank line becomes two spaces (ReplaceLineEndings), and a break between them would
        // start the second line one space in, since a TextBlock keeps the spaces after an explicit LineBreak.
        block.Inlines.Add(new Run(string.Join(' ', words.Skip(low)).TrimStart()));
        InvalidateMeasure();
        return true;
    }

    // How wide `text` is on one line in the block's own font, as the TextBlock would draw it.
    double WidthOf(string text)
    {
        var block = Block;
        var face = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, block.FlowDirection, face, block.FontSize, Brushes.Black,
            null, TextOptions.GetTextFormattingMode(block), VisualTreeHelper.GetDpi(block).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    /// <summary>Whether the title is folded to <see cref="FoldedLines"/> lines when it needs more (the default).</summary>
    internal bool Folded
    {
        get => folded;
        set
        {
            if (folded == value) return;
            folded = value;
            InvalidateMeasure();
        }
    }

    /// <summary>Whether the whole title needs more than <see cref="FoldedLines"/> lines at the width it has, folded or not.</summary>
    internal bool IsCut => cut;

    /// <summary>Told after a click flipped <see cref="Folded"/>, with the new value.</summary>
    internal Action<bool>? FoldChanged { get; set; }

    protected override Size MeasureOverride(Size constraint)
    {
        var block = Block;
        block.Measure(new Size(constraint.Width, double.PositiveInfinity));
        var whole = block.DesiredSize;
        var folding = FoldedLines * block.LineHeight;
        var nowCut = whole.Height > folding + 0.5;
        if (nowCut != cut)
        {
            cut = nowCut;
            // Only what the pointer shows changes with this, never the layout, so it is safe to set while measuring.
            block.Cursor = cut ? Cursors.Hand : null;
        }
        // The full title is the tooltip only while some of it is hidden.
        var tip = cut && folded ? title : null;
        if (!Equals(block.ToolTip, tip)) block.ToolTip = tip;
        if (!(cut && folded)) return whole;
        block.Measure(new Size(constraint.Width, folding));
        return block.DesiredSize;
    }

    void OnBlockPressed(object sender, MouseButtonEventArgs e)
    {
        // A title that fits has no click: it behaves as it did before this existed.
        if (!cut || e.Handled) return;
        e.Handled = true;
        Folded = !folded;
        FoldChanged?.Invoke(folded);
    }
}
