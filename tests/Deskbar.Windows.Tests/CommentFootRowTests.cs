using System.Windows;
using System.Windows.Controls;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// Deskbar task afeee4ef: the foot row of a comment box (CommentFootRow), the tick on its left and the session's permission mode
// pill at its right end, with two fake children at two widths. No window: the panel is measured and arranged by hand.
public sealed class CommentFootRowTests
{
    static Border Fixed(double width, double height) => new() { Width = width, Height = height };

    static CommentFootRow Laid(double available, UIElement first, UIElement? second)
    {
        var row = new CommentFootRow();
        row.Children.Add(first);
        if (second is not null) row.Children.Add(second);
        row.Measure(new Size(available, double.PositiveInfinity));
        row.Arrange(new Rect(0, 0, available, row.DesiredSize.Height));
        return row;
    }

    [Fact]
    public void Both_fit_on_one_row_the_first_at_the_left_the_second_at_the_right_end_each_centred() => StaThread.Run(() =>
    {
        var (tick, pill) = (Fixed(120, 20), Fixed(100, 16));
        var row = Laid(300, tick, pill);

        Assert.True(row.OnOneRow);
        Assert.Equal(20, row.DesiredSize.Height);
        // It asks for what the two need with their gap, and is given the row: the pill stands at the row's right end.
        Assert.Equal(226, row.DesiredSize.Width);
        Assert.Equal(new Point(0, 0), tick.TranslatePoint(new Point(0, 0), row));
        Assert.Equal(new Point(200, 2), pill.TranslatePoint(new Point(0, 0), row));
    });

    [Fact]
    public void When_they_do_not_fit_the_second_takes_a_row_of_its_own_at_the_right_end_at_its_full_width() => StaThread.Run(() =>
    {
        var (tick, pill) = (Fixed(120, 20), Fixed(100, 16));
        // 120 + 6 + 100 = 226: one DIP short.
        var row = Laid(225, tick, pill);

        Assert.False(row.OnOneRow);
        Assert.Equal(36, row.DesiredSize.Height);
        Assert.Equal(new Point(0, 0), tick.TranslatePoint(new Point(0, 0), row));
        Assert.Equal(new Point(125, 20), pill.TranslatePoint(new Point(0, 0), row));
        Assert.Equal(100, pill.ActualWidth);
        Assert.True(Laid(226, Fixed(120, 20), Fixed(100, 16)).OnOneRow);
    });

    // A pill not drawn (no mode known, or no session) takes no room and no gap, and a tick not drawn leaves the pill alone at the
    // right end: the row is as it was with the tick alone.
    [Fact]
    public void A_collapsed_child_takes_no_room_and_a_lone_child_stands_as_it_would_alone() => StaThread.Run(() =>
    {
        var (tick, hiddenPill) = (Fixed(120, 20), new Border { Width = 100, Height = 16, Visibility = Visibility.Collapsed });
        var withHidden = Laid(150, tick, hiddenPill);
        Assert.True(withHidden.OnOneRow);
        Assert.Equal(new Size(120, 20), withHidden.DesiredSize);

        var alone = Laid(150, Fixed(120, 20), null);
        Assert.Equal(withHidden.DesiredSize, alone.DesiredSize);

        var (hiddenTick, pill) = (new Border { Width = 120, Height = 20, Visibility = Visibility.Collapsed }, Fixed(100, 16));
        var pillAlone = Laid(150, hiddenTick, pill);
        Assert.True(pillAlone.OnOneRow);
        Assert.Equal(16, pillAlone.DesiredSize.Height);
        Assert.Equal(new Point(50, 0), pill.TranslatePoint(new Point(0, 0), pillAlone));
    });
}
