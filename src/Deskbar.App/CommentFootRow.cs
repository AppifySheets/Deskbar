using System.Windows;
using System.Windows.Controls;

namespace Deskbar.App;

/// <summary>
/// The foot of a comment box (Deskbar task afeee4ef): the row under the box with the "Stop Claude's turn and send now" tick on
/// its left and, on a task's page that follows a running session, the session's permission mode as a pill at its right end
/// (TasksWindow.SessionMode.cs). Two children at most: the tick first, the pill second.
/// </summary>
/// <remarks>
/// <para>
/// THE FIRST CHILD IS THE MODEL'S PILL NOW (Deskbar task 86347515, TasksWindow.SessionModel.cs). The tick became a button in the box
/// (Deskbar task 7db38826) and left its place empty; what is said about the tick below holds for whatever stands there.
/// </para>
/// <para>
/// A USER, 2026-12-08: the mode line "looks ugly and out of place". It stood on a row of its own under the tick, in a terminal
/// font, from the far left edge. The user picked a pill on the tick's row, at its right end, so the mode costs no row of its
/// own and its right edge lines up with the box's (and the send button's) above.
/// </para>
/// <para>
/// ONE ROW WHEN BOTH FIT, TWO WHEN NOT, IN ONE LAYOUT PASS. The panel's narrowest width is 360 DIP and "Bypass permissions"
/// is the widest pill, so at the narrowest the two may not fit side by side. Then the pill goes on a row of its own right
/// under the tick, still at the right end and at its full width: its words are never cut to make room. Both children are
/// measured without a limit in width, and the panel then decides from the widths, so there is no second pass and no flicker,
/// as a SizeChanged handler that moved the pill would cost.
/// </para>
/// <para>
/// WITH ONE CHILD, IT IS NOT THERE. A box with no pill (every box but a task page's, a page that follows no session, a mode not
/// known yet: the pill is then collapsed and measures nothing) is laid out as the tick alone was when it stood in the box's
/// StackPanel: its own size, at the left, nothing added. A page with no tick (the tick's collapsed Border) has the pill alone
/// on the row, at the right end.
/// </para>
/// </remarks>
internal sealed class CommentFootRow : Panel
{
    /// <summary>The least room between the tick and the pill when they stand on one row.</summary>
    internal const double Gap = 6;

    // What MeasureOverride decided, for ArrangeOverride.
    bool oneRow = true;

    UIElement? First => Children.Count > 0 ? Children[0] : null;

    UIElement? Second => Children.Count > 1 ? Children[1] : null;

    /// <summary>For the tests: whether the two children stand on one row after the last layout.</summary>
    internal bool OnOneRow => oneRow;

    protected override Size MeasureOverride(Size available)
    {
        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        First?.Measure(unbounded);
        Second?.Measure(unbounded);
        var (first, second) = (First?.DesiredSize ?? default, Second?.DesiredSize ?? default);
        // A collapsed child measures nothing and takes no room, so it neither needs a gap nor forces a second row.
        var both = first.Width > 0 && second.Width > 0;
        oneRow = !both || double.IsInfinity(available.Width) || first.Width + Gap + second.Width <= available.Width;
        // The row asks for what its children need and no more, as the tick alone did: a parent that stretches it (every comment
        // box's stack does) still hands the whole width to ArrangeOverride, which is what puts the pill at the right end.
        var needed = oneRow ? first.Width + (both ? Gap : 0) + second.Width : Math.Max(first.Width, second.Width);
        return new Size(Math.Min(needed, available.Width), oneRow ? Math.Max(first.Height, second.Height) : first.Height + second.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (first, second) = (First?.DesiredSize ?? default, Second?.DesiredSize ?? default);
        // On one row each child is centred on the row's height (the pill and the tick are not the same height); on two, the
        // tick has the first row and the pill the second.
        var rowHeight = oneRow ? finalSize.Height : first.Height;
        // Neither child is given more than the row has: one wider than the row is cut at the row's edge, as the tick alone was.
        First?.Arrange(new Rect(0, oneRow ? (rowHeight - first.Height) / 2 : 0, Math.Min(first.Width, finalSize.Width), first.Height));
        var secondWidth = Math.Min(second.Width, finalSize.Width);
        Second?.Arrange(new Rect(finalSize.Width - secondWidth, oneRow ? (rowHeight - second.Height) / 2 : first.Height, secondWidth, second.Height));
        return finalSize;
    }
}
