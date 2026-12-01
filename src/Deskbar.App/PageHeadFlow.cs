using System.Windows;
using System.Windows.Controls;

namespace Deskbar.App;

/// <summary>
/// A task page's top row: the back arrow and the state tile on the left, the strip of buttons ending in "⋯" on the right,
/// and the title, which flows around the buttons when it is long (task 5046fbdb, option C of
/// https://claude.ai/artifact/3Uyh8j47h4bgD6CtNRcHEK; <see cref="PageTitleBlock"/> says how the title is cut).
/// </summary>
/// <remarks>
/// <para>
/// Before this the row was a DockPanel: the lead docked left, the strip docked right, and the title filled what was left
/// between them. The strip's column then ran down the whole height of the title, so a dictated title wrapped in about
/// 170 DIP at the panel's default width with nothing under the buttons (the owner's screenshot: nine lines of four words).
/// </para>
/// <para>
/// Now the lead and the strip are laid out first, at the top. The strip gets the width less the lead and
/// <see cref="TitleFloor"/>, as PageTitleRoom gave it, so the strip fits as many buttons as it did. The room between the
/// tile and the strip is the title's first line. A title that fits it (or one that cannot start there at all) stays in
/// that column, centred on the row's height, as it always was. A longer one is laid out from <see cref="TextLeft"/>
/// (under the tile, on the state row's edge) across the full width: its first line, after a spacer, beside the buttons,
/// the rest under them. The title is the first child, so the tile and the strip are drawn over the title's box and keep
/// their clicks; the title's first line ends before the strip, so no text is under a button.
/// </para>
/// <para>
/// The title may be something other than a <see cref="PageTitleBlock"/>: while the title is being edited it is the
/// editor, which keeps the column beside the buttons.
/// </para>
/// </remarks>
internal sealed class PageHeadFlow : Panel
{
    readonly IReadOnlyList<UIElement> lead;
    readonly UIElement? strip;
    readonly UIElement title;
    // What MeasureOverride decided, for ArrangeOverride: where the lead ends, how wide the strip is, whether the title flows.
    double leadRight;
    double stripWidth;
    bool flows;

    /// <param name="lead">The back arrow (absent in a task window) and the state tile, left to right.</param>
    /// <param name="strip">The page's buttons ending in "⋯"; absent on a task that is closing.</param>
    /// <param name="title">The title block, or the title's editor while it is open.</param>
    internal PageHeadFlow(IReadOnlyList<UIElement> lead, UIElement? strip, UIElement title)
    {
        this.lead = lead;
        this.strip = strip;
        this.title = title;
        // The title first, under everything else: a flowing title's box starts at TextLeft, over most of the tile, and a
        // TextBlock takes the mouse anywhere in its box, so on top it would take the tile's recheck click and tooltip (the
        // review of this change). The lead and then the strip are drawn over it and keep their clicks.
        Children.Add(title);
        lead.ToList().ForEach(part => Children.Add(part));
        if (strip is not null) Children.Add(strip);
    }

    /// <summary>The least the title's first line keeps beside the strip (TasksWindow.PageTitleFloor).</summary>
    internal double TitleFloor { get; init; }

    /// <summary>Where a flowing title's later lines start: under the tile, on the edge the state row below starts at.</summary>
    internal double TextLeft { get; init; }

    protected override Size MeasureOverride(Size available)
    {
        // A page always gives the header a width; infinity would only come from a host that sizes to content, where the
        // title then has the row to itself and nothing flows.
        var width = double.IsInfinity(available.Width) ? 0 : available.Width;
        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        lead.ToList().ForEach(part => part.Measure(unbounded));
        leadRight = lead.Sum(part => part.DesiredSize.Width);
        strip?.Measure(new Size(Math.Max(0, width - leadRight - TitleFloor), double.PositiveInfinity));
        stripWidth = strip?.DesiredSize.Width ?? 0;
        var column = Math.Max(0, width - leadRight - stripWidth);
        flows = width > 0 && title is PageTitleBlock block && block.Fit(leadRight - TextLeft, column);
        title.Measure(new Size(flows ? Math.Max(0, width - TextLeft) : column, double.PositiveInfinity));
        var height = new[] { title.DesiredSize.Height, strip?.DesiredSize.Height ?? 0 }.Concat(lead.Select(part => part.DesiredSize.Height)).Max();
        return new Size(width > 0 ? width : leadRight + title.DesiredSize.Width + stripWidth, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rowHeight = finalSize.Height;
        // The lead at the top, side by side: the arrow and the tile line up with the buttons and the title's first line.
        lead.Aggregate(0.0, (x, part) =>
        {
            part.Arrange(new Rect(x, 0, part.DesiredSize.Width, part.DesiredSize.Height));
            return x + part.DesiredSize.Width;
        });
        strip?.Arrange(new Rect(Math.Max(0, finalSize.Width - stripWidth), 0, stripWidth, strip.DesiredSize.Height));
        var titleHeight = title.DesiredSize.Height;
        if (flows) title.Arrange(new Rect(TextLeft, 0, Math.Max(0, finalSize.Width - TextLeft), titleHeight));
        else
        {
            // In the column the title is centred on the row, as the DockPanel's VerticalAlignment.Center put it before.
            var column = Math.Max(0, finalSize.Width - leadRight - stripWidth);
            title.Arrange(new Rect(leadRight, Math.Max(0, (rowHeight - titleHeight) / 2), column, titleHeight));
        }
        return finalSize;
    }
}
