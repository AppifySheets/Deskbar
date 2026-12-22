using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Deskbar.App;

// WHEN THE ROWS ARE TALLER THAN THE BAR (Deskbar task 6f2f02d7, "Bar clips its bottom workspace rows with no sign").
//
// A docked bar is as tall as its screen. Its rows used to sit in a plain StackPanel, and once the rows plus the footer
// (task list, stats, tray) were taller than the screen, WPF arranged the rows area at its own desired height and clipped
// it: the last rows were simply not drawn. Measured on Petre's bar, 30 rows on two 4K screens: "freight" had no row at
// all and "contabo" was cut in half, with nothing to say so. A workspace brought to the front could land down there and
// be invisible, which is how a break-out from the messengers workspace went unseen (Deskbar #1101).
//
// Petre's pick from the mockup: "A, with B as the backstop".
//   A  The task list gives way first: on a docked bar it drops below its old floor of three lines, down to one, so the
//      rows are all drawn (FloatingBar.TaskList.cs, DockedLinesFloor). That covers the measured case.
//   B  Only when one task line still leaves the rows short do the rows scroll, here. Everything under the first row
//      scrolls; the first row (the pinned row, which carries Start, search, the pinned apps and the bar's own buttons)
//      stays put. A switch brings the row in front into view, and a chip at each cut says how many rows are out of sight.
//
// THE TWO PANELS, AND WHY BOTH.
// WPF never arranges an element smaller than it asked to be: arranged short, it is laid out at its desired height and
// clipped by its parent. So a panel that wants to scroll has to ASK for no more than the height there is, and a
// StackPanel never tells its children that height (it measures them with an infinite one). RowsAreaPanel replaces the
// rows area's StackPanel: it stacks its children exactly as a StackPanel does, but measures the rows panel with the
// height its other children leave, so the rows panel can ask for at most that and is arranged at it.
//
// The task list's fit (FloatingBar.LineRoom) needs what the rows would take UNSCROLLED, and the rows panel's desired
// height is now capped, so the panel keeps that in FullHeight and LineRoom reads it. Without that the room would read as
// exactly what the lines have now, every line count would look right, and A would never give the rows their room.

/// <summary>
/// The rows area: stacks its children top to bottom like a vertical StackPanel, except that a <see cref="BarRowsPanel"/>
/// among them is measured with the height the others leave, so it can scroll instead of being clipped.
/// </summary>
public sealed class RowsAreaPanel : Panel
{
    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren.Cast<UIElement>().ToList();
        var unbounded = new Size(available.Width, double.PositiveInfinity);
        // Everything but the rows first, at the height it wants, as a StackPanel would measure it.
        children.Where(child => child is not BarRowsPanel).ToList().ForEach(child => child.Measure(unbounded));
        var others = children.Where(child => child is not BarRowsPanel).Sum(child => child.DesiredSize.Height);
        // The rows get what is left. Floating, the bar sizes to its content and the height is infinite, so the rows get
        // all they want and nothing ever scrolls.
        var left = double.IsPositiveInfinity(available.Height) ? double.PositiveInfinity : Math.Max(0, available.Height - others);
        children.OfType<BarRowsPanel>().ToList().ForEach(rows => rows.Measure(new Size(available.Width, left)));
        return new Size(
            children.Select(child => child.DesiredSize.Width).DefaultIfEmpty(0).Max(),
            children.Sum(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        // Top to bottom, each at its desired height, full width: a StackPanel's arrange.
        InternalChildren.Cast<UIElement>().Aggregate(0.0, (top, child) =>
        {
            child.Arrange(new Rect(0, top, final.Width, child.DesiredSize.Height));
            return top + child.DesiredSize.Height;
        });
        return final;
    }
}

/// <summary>
/// The workspace rows (FloatingBar's <c>Rows</c>): a vertical stack whose first child stays put and whose other children
/// scroll when the stack is taller than the height it is given. See the comment at the top of this file.
/// </summary>
public sealed class BarRowsPanel : Panel
{
    // How far the rows under the first are scrolled up, in DIP; 0 unless they overflow.
    double offset;

    // The last arrange's numbers: the height on show, the first row's height (which never scrolls), and how much the
    // rows are taller than the height on show.
    double viewport;
    double fixedTop;
    double overflow;

    // The rows clipped because they scroll under the first row, so their clips can be taken off again.
    readonly HashSet<UIElement> clipped = [];

    // What KeepInView last acted on: a new row in front, or a change in the overflow, brings the row in front into view
    // again; anything else leaves the user's own scrolling alone.
    string? keptKey;
    double keptOverflow;

    RowsOverflowChips? chips;

    public BarRowsPanel()
    {
        Loaded += (_, _) => AttachChips();
        Unloaded += (_, _) => DetachChips();
    }

    /// <summary>What the rows would take unscrolled: the sum of every child's desired height (see FloatingBar.LineRoom).</summary>
    public double FullHeight { get; private set; }

    /// <summary>How far the rows are scrolled, in DIP.</summary>
    public double Offset => offset;

    /// <summary>How much taller the rows are than the height on show, 0 when they all fit.</summary>
    public double Overflow => overflow;

    /// <summary>Rows out of sight above and below, as the chips count them.</summary>
    public int HiddenAbove { get; private set; }

    public int HiddenBelow { get; private set; }

    /// <summary>
    /// Every workspace row inside the panel (the bar hands in its own walk, FloatingBar.RowElements), for counting what
    /// is out of sight; a group's rows count one each. With none set, each child counts as one row.
    /// </summary>
    public Func<IEnumerable<FrameworkElement>>? RowsInside { get; set; }

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren.Cast<UIElement>().ToList();
        // Each child at the height it wants, as a vertical StackPanel measures it.
        children.ForEach(child => child.Measure(new Size(available.Width, double.PositiveInfinity)));
        FullHeight = children.Sum(child => child.DesiredSize.Height);
        // Asking for more than there is would only get the panel laid out at that and clipped (see the top of the file).
        // But never less than the first row: it carries Start, search and the bar's buttons, and on a short screen with a
        // long window list under the rows (RowsAreaPanel's other children) the height left could be less than it.
        var first = children.Count > 0 ? children[0].DesiredSize.Height : 0;
        return new Size(children.Select(child => child.DesiredSize.Width).DefaultIfEmpty(0).Max(), Math.Max(first, Math.Min(FullHeight, available.Height)));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var children = InternalChildren.Cast<UIElement>().ToList();
        viewport = final.Height;
        fixedTop = children.Count > 0 ? children[0].DesiredSize.Height : 0;
        var was = (overflow, offset);
        overflow = Math.Max(0, FullHeight - final.Height);
        offset = Math.Clamp(offset, 0, overflow);
        // Scrolling, the rows run past the panel's foot, and what is past it must not paint over the footer. Only then:
        // a ring or a glide that reaches a hair outside the rows is left alone while they all fit.
        ClipToBounds = overflow > 0;

        // The first row where it always is; every other one at its place in the stack, less the scroll.
        children.Select((child, index) => (child, index)).Aggregate(0.0, (natural, item) =>
        {
            var (child, index) = item;
            var height = child.DesiredSize.Height;
            var top = index == 0 ? natural : natural - offset;
            child.Arrange(new Rect(0, top, final.Width, height));
            ClipUnderFirstRow(child, index, top, height, final.Width);
            return natural + height;
        });
        // Rows the last rebuild replaced keep no entry.
        clipped.IntersectWith(children);

        CountHidden(children);
        if (ClickTrace.On && (Math.Abs(was.overflow - overflow) > 0.5 || Math.Abs(was.offset - offset) > 0.5))
            ClickTrace.Write($"rows: overflow {overflow:F1} offset {offset:F1} of {FullHeight:F1} in {viewport:F1}, out of sight {HiddenAbove} above {HiddenBelow} below");
        chips?.InvalidateVisual();
        return final;
    }

    // A row scrolled up under the first row would paint over it (the first row's band is see-through), so the part of it
    // above the first row's foot is clipped away; a clip also keeps a click there from reaching it.
    void ClipUnderFirstRow(UIElement child, int index, double top, double height, double width)
    {
        var hiddenTop = index == 0 ? 0 : fixedTop - top;
        if (hiddenTop <= 0)
        {
            if (clipped.Remove(child)) child.Clip = null;
            return;
        }
        // The clip is in the child's own space, which starts at its slot's top plus its top margin (a group's family box
        // has 1, rows overlap by -1), and spans its rendered size.
        var margin = (child as FrameworkElement)?.Margin ?? default;
        var local = hiddenTop - margin.Top;
        var size = child.RenderSize;
        child.Clip = new RectangleGeometry(new Rect(-margin.Left, Math.Clamp(local, 0, size.Height), size.Width + margin.Left + margin.Right, Math.Max(0, size.Height - Math.Max(0, local))));
        clipped.Add(child);
    }

    // How many rows are mostly out of sight above and below; the first child's rows never are.
    void CountHidden(IReadOnlyList<UIElement> children)
    {
        if (overflow <= 0 || children.Count == 0)
        {
            (HiddenAbove, HiddenBelow) = (0, 0);
            return;
        }
        var first = children[0];
        var rows = (RowsInside?.Invoke() ?? children.OfType<FrameworkElement>()).Where(row => row != first && !row.IsDescendantOf(first)).ToList();
        var spans = rows.Select(row => (top: TopOf(row), height: row.RenderSize.Height)).Where(span => span.height > 0).ToList();
        HiddenAbove = spans.Count(span => VisiblePart(span.top, span.height) < span.height / 2 && span.top < fixedTop);
        HiddenBelow = spans.Count(span => VisiblePart(span.top, span.height) < span.height / 2 && span.top >= fixedTop);
    }

    double VisiblePart(double top, double height) => Math.Max(0, Math.Min(top + height, viewport) - Math.Max(top, fixedTop));

    // An element's top in the panel, from the layout's offsets alone: a row gliding to its new place (FloatingBar.Motion)
    // carries a RenderTransform, and the scroll must follow where layout put it, not where the glide shows it.
    double TopOf(Visual element)
    {
        var y = 0.0;
        for (var node = element; node is not null && node != this; node = VisualTreeHelper.GetParent(node) as Visual)
            y += VisualTreeHelper.GetOffset(node).Y;
        return y;
    }

    /// <summary>
    /// Brings <paramref name="row"/>, the row in front, into view when it is a new one (by <paramref name="key"/>) or the
    /// overflow changed; otherwise leaves the scroll alone, so a row scrolled to by hand stays. Called by the bar after
    /// every layout pass while the rows overflow, and with nulls when they do not, so the next overflow starts fresh.
    /// </summary>
    public void KeepInView(FrameworkElement? row, string? key)
    {
        var overflowNow = Math.Round(overflow, 1);
        if (key == keptKey && Math.Abs(overflowNow - keptOverflow) < 0.05) return;
        (keptKey, keptOverflow) = (key, overflowNow);
        if (row is null || overflow <= 0 || InternalChildren.Count == 0 || !row.IsDescendantOf(this) || row.IsDescendantOf(InternalChildren[0])) return;
        var top = TopOf(row) + offset;
        var bottom = top + row.RenderSize.Height;
        // The smallest scroll that shows the whole row: up to it when it is above the cut, down to it when below. A row
        // taller than the band below the first row (the row in front with its titled window list) shows its top, its
        // name and first icons, as FrameworkElement.BringIntoView would.
        var tall = bottom - top >= viewport - fixedTop;
        var target = top - offset < fixedTop || tall ? top - fixedTop
            : bottom - offset > viewport ? bottom - viewport
            : offset;
        ScrollTo(target);
    }

    /// <summary>
    /// The part of <paramref name="bounds"/> (in <paramref name="ancestor"/>'s coordinates) that can be seen: inside the
    /// panel, and for anything but the first row, below the first row's foot. Empty when none of it shows. For code that
    /// finds rows by geometry rather than by hit test (the docked edge strip, arrange mode): a row scrolled out of sight
    /// is still laid out, under the first row or past the panel's foot over the footer.
    /// </summary>
    public Rect Shown(Visual element, Rect bounds, Visual ancestor)
    {
        if (!element.IsDescendantOf(this) || !IsDescendantOf(ancestor)) return bounds;
        var first = InternalChildren.Count > 0 ? InternalChildren[0] : null;
        var top = first is not null && (element == first || element.IsDescendantOf(first)) ? 0 : Math.Min(fixedTop, RenderSize.Height);
        var band = TransformToAncestor(ancestor).TransformBounds(new Rect(0, top, RenderSize.Width, Math.Max(0, RenderSize.Height - top)));
        return Rect.Intersect(bounds, band);
    }

    /// <summary>
    /// While something is dragged over the rows (arrange mode), a pointer within a row's height of the band's top or foot
    /// scrolls that way, so a row out of sight can still be reached. <paramref name="y"/> is in the panel's coordinates.
    /// </summary>
    public void ScrollNear(double y)
    {
        if (overflow <= 0) return;
        if (y < fixedTop + 20) ScrollTo(offset - 10);
        else if (y > viewport - 20) ScrollTo(offset + 10);
    }

    /// <summary>Scrolls the rows under the first to <paramref name="target"/> DIP, clamped to what overflows.</summary>
    public void ScrollTo(double target)
    {
        var clamped = Math.Clamp(target, 0, overflow);
        if (Math.Abs(clamped - offset) < 0.05) return;
        offset = clamped;
        InvalidateArrange();
    }

    // What a chip's click scrolls: the height on show under the first row, less a row's worth so the row at the cut
    // stays in sight as a landmark.
    double Page => Math.Max(20, viewport - fixedTop - 20);

    internal void PageUp() => ScrollTo(offset - Page);

    internal void PageDown() => ScrollTo(offset + Page);

    // The wheel scrolls the rows while they overflow, about two rows a notch; otherwise it is left to whoever wants it.
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled || overflow <= 0) return;
        ScrollTo(offset - e.Delta / 120.0 * 40);
        e.Handled = true;
    }

    void AttachChips()
    {
        if (chips is not null || AdornerLayer.GetAdornerLayer(this) is not { } layer) return;
        chips = new RowsOverflowChips(this);
        layer.Add(chips);
    }

    void DetachChips()
    {
        if (chips is null) return;
        AdornerLayer.GetAdornerLayer(this)?.Remove(chips);
        chips = null;
    }

    // Where each chip is drawn, in the panel's coordinates, or none: read by the chips to paint and to take a click.
    internal Rect? ChipAbove(Size size) => HiddenAbove == 0 ? null : new Rect((RenderSize.Width - size.Width) / 2, fixedTop + 1, size.Width, size.Height);

    internal Rect? ChipBelow(Size size) => HiddenBelow == 0 ? null : new Rect((RenderSize.Width - size.Width) / 2, viewport - size.Height - 1, size.Width, size.Height);
}

// The two chips, drawn over the rows in the window's adorner layer so no row covers them: "▴ 2 rows above" under the
// first row and "▾ 3 rows below" at the foot. A click on one scrolls a page that way. Everywhere else the adorner lets
// the pointer through to the rows (HitTestCore).
sealed class RowsOverflowChips(BarRowsPanel rows) : Adorner(rows)
{
    static readonly Brush ChipFill = Frozen(new SolidColorBrush(Theme.Paint(Color.FromArgb(0xE6, 0x3D, 0x46, 0x56))));
    static readonly Brush ChipText = Frozen(new SolidColorBrush(Theme.Paint(Color.FromRgb(0xEC, 0xEF, 0xF3))));
    static readonly Pen ChipRim = Frozen(new Pen(new SolidColorBrush(Theme.Paint(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF))), 1));

    static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    FormattedText Text(string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(TextElement.GetFontFamily(rows), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        10.5, ChipText, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    static string Words(int count, string where) => $"{count} {(count == 1 ? "row" : "rows")} {where}";

    (FormattedText text, Rect box)? Above()
    {
        var text = Text($"▴ {Words(rows.HiddenAbove, "above")}");
        return rows.ChipAbove(SizeOf(text)) is { } box ? (text, box) : null;
    }

    (FormattedText text, Rect box)? Below()
    {
        var text = Text($"▾ {Words(rows.HiddenBelow, "below")}");
        return rows.ChipBelow(SizeOf(text)) is { } box ? (text, box) : null;
    }

    static Size SizeOf(FormattedText text) => new(Math.Ceiling(text.Width) + 14, Math.Ceiling(text.Height) + 2);

    protected override void OnRender(DrawingContext dc)
    {
        new[] { Above(), Below() }.OfType<(FormattedText text, Rect box)>().ToList().ForEach(chip =>
        {
            dc.DrawRoundedRectangle(ChipFill, ChipRim, chip.box, chip.box.Height / 2, chip.box.Height / 2);
            dc.DrawText(chip.text, new Point(chip.box.X + 7, chip.box.Y + 1));
        });
    }

    // Only the chips take the pointer; the rest of the rows stay clickable through the adorner.
    protected override HitTestResult? HitTestCore(PointHitTestParameters hit) =>
        Above()?.box.Contains(hit.HitPoint) == true || Below()?.box.Contains(hit.HitPoint) == true
            ? new PointHitTestResult(this, hit.HitPoint)
            : null;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        if (Above()?.box.Contains(at) == true) rows.PageUp();
        else if (Below()?.box.Contains(at) == true) rows.PageDown();
        else return;
        e.Handled = true;
    }

    // The wheel over a chip scrolls the rows as it does over the rows themselves.
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        rows.ScrollTo(rows.Offset - e.Delta / 120.0 * 40);
        e.Handled = true;
    }
}
