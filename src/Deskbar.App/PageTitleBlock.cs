using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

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
/// tag, text and automation name (the whole title, folded or not), so what reads the page finds it where it was.
/// </remarks>
internal sealed class PageTitleBlock : Decorator
{
    /// <summary>The lines a folded title shows.</summary>
    internal const int FoldedLines = 2;

    bool folded = true;
    bool cut;

    internal PageTitleBlock(TextBlock block)
    {
        Child = block;
        block.MouseLeftButtonDown += OnBlockPressed;
    }

    /// <summary>The text block that holds the title.</summary>
    internal TextBlock Block => (TextBlock)Child;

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
        var tip = cut && folded ? block.Text : null;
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
