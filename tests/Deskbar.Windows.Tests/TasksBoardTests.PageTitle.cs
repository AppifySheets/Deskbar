using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// A TASK PAGE'S TITLE SHOWS TWO LINES AT MOST (task e487e2e6; the owner: "this top bar is taking too much space sometimes").
// A dictated title of nine lines pushed the chat down. A long one is folded to two lines ending in "…"; a click shows all of
// it and a second click folds it again; a redraw keeps it as it was; a title that fits in two lines is untouched.
public partial class TasksBoardTests
{
    static readonly string LongTitle = "Dictated request: " + string.Join(" ", Enumerable.Repeat("make the top bar of the page take less room when the title is long", 6));

    // A page of a task with a session and the given title, in the Inbox, at the panel's default width.
    static Board OpenPageTitled(string title, out Guid id)
    {
        var t = Build(width: 460, sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray());
        id = InboxTasks(t).Idle;
        Assert.True(t.Tasks.Rename(id, title).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();
        return t;
    }

    static PageTitleBlock PageTitleOf(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<PageTitleBlock>().Single();

    // Whether `what` is `ancestor` or inside it in the visual tree.
    static bool IsWithin(DependencyObject what, DependencyObject ancestor) =>
        what == ancestor || (VisualTreeHelper.GetParent(what) is { } parent && IsWithin(parent, ancestor));

    static void PressTitle(PageTitleBlock title) =>
        title.Block.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = title.Block });

    [Fact]
    public void A_long_page_title_is_folded_to_two_lines_and_keeps_its_whole_text() => StaThread.Run(() =>
    {
        using var t = OpenPageTitled(LongTitle, out _);
        var title = PageTitleOf(t);
        var block = title.Block;
        Console.WriteLine($"MEASURED: folded {block.ActualHeight:0.#} tall, line {block.LineHeight:0.##}");

        Assert.True(title.IsCut);
        Assert.True(title.Folded);
        Assert.Equal(2 * block.LineHeight, block.ActualHeight, 1);
        // The block is still the one the tests and screen readers find, with the whole title as its name. Its Text has the
        // break that sends the rest under the buttons (task 5046fbdb), so the whole title is Title.
        Assert.Equal("task-title", block.Tag);
        Assert.Equal(LongTitle, title.Title);
        Assert.Equal(LongTitle, System.Windows.Automation.AutomationProperties.GetName(block));
        Assert.Equal(TextTrimming.CharacterEllipsis, block.TextTrimming);
        Assert.Equal(Cursors.Hand, block.Cursor);
        Assert.Equal(LongTitle, block.ToolTip);
    });

    [Fact]
    public void A_click_unfolds_the_title_and_a_second_click_folds_it() => StaThread.Run(() =>
    {
        using var t = OpenPageTitled(LongTitle, out _);
        var title = PageTitleOf(t);
        var folded = title.Block.ActualHeight;

        PressTitle(title);
        t.Window.UpdateLayout();
        Console.WriteLine($"MEASURED: unfolded {title.Block.ActualHeight:0.#} tall, folded {folded:0.#}");
        Assert.False(title.Folded);
        Assert.True(title.Block.ActualHeight > folded + title.Block.LineHeight);
        // Whole again: no tooltip repeating what is shown, but it is still a click to fold it.
        Assert.Null(title.Block.ToolTip);
        Assert.Equal(Cursors.Hand, title.Block.Cursor);

        PressTitle(title);
        t.Window.UpdateLayout();
        Assert.True(title.Folded);
        Assert.Equal(folded, title.Block.ActualHeight, 1);
    });

    [Fact]
    public void A_redraw_keeps_an_unfolded_title_unfolded_and_it_is_per_task() => StaThread.Run(() =>
    {
        using var t = OpenPageTitled(LongTitle, out var id);
        var before = PageTitleOf(t);
        PressTitle(before);
        t.Window.UpdateLayout();
        var unfolded = before.Block.ActualHeight;

        // Draw builds the page again: a new block, which must come out unfolded.
        t.Tasks.Comment(id, Maybe<string>.None, "A comment that redraws the page");
        t.Window.UpdateLayout();
        var after = PageTitleOf(t);
        Assert.NotSame(before, after);
        Assert.False(after.Folded);
        Assert.Equal(unfolded, after.Block.ActualHeight, 1);

        // Another task's page is folded: the choice belongs to the task it was made on.
        var other = InboxTasks(t).Working;
        t.Tasks.Rename(other, LongTitle);
        t.Controller.ShowTask(other);
        t.Window.UpdateLayout();
        Assert.True(PageTitleOf(t).Folded);
    });

    [Fact]
    public void A_title_that_fits_in_two_lines_is_as_it_was() => StaThread.Run(() =>
    {
        using var t = OpenPageTitled("Read the extension", out _);
        var title = PageTitleOf(t);
        var block = title.Block;

        Assert.False(title.IsCut);
        Assert.Null(block.ToolTip);
        Assert.Null(block.Cursor);
        Assert.Equal("Read the extension", block.Text);
        Assert.True(block.ActualHeight <= block.LineHeight + 0.5);
        // It fits beside the buttons, so it stays in the column there, one plain run (task 5046fbdb).
        Assert.False(title.Flows);
        // A click on it does nothing: it stays folded (the default) and uncut.
        PressTitle(title);
        t.Window.UpdateLayout();
        Assert.True(title.Folded);
        Assert.False(title.IsCut);
    });

    // THE "…" REALLY IS DRAWN. TextBlock gives no way to ask, so the folded block and a copy of it with trimming off and
    // the same height are drawn to bitmaps: line 1 must be the same, and line 2, where the ellipsis sits, must differ.
    [Fact]
    public void The_folded_title_ends_its_second_line_with_an_ellipsis() => StaThread.Run(() =>
    {
        PageTitleBlock Make(TextTrimming trimming)
        {
            var text = new TextBlock
            {
                Text = LongTitle, FontSize = 16, LineHeight = 22, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextWrapping = TextWrapping.Wrap, TextTrimming = trimming, Foreground = Brushes.White,
            };
            var title = new PageTitleBlock(text);
            title.Measure(new Size(300, 1000));
            title.Arrange(new Rect(0, 0, 300, title.DesiredSize.Height));
            title.UpdateLayout();
            return title;
        }
        byte[] Draw(PageTitleBlock title)
        {
            var bitmap = new RenderTargetBitmap(300, 44, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(title);
            var pixels = new byte[300 * 44 * 4];
            bitmap.CopyPixels(pixels, 300 * 4, 0);
            return pixels;
        }
        var trimmed = Make(TextTrimming.CharacterEllipsis);
        var clipped = Make(TextTrimming.None);
        Assert.True(trimmed.IsCut);
        Assert.Equal(44, trimmed.Block.ActualHeight, 1);
        var a = Draw(trimmed);
        var b = Draw(clipped);
        var row = 300 * 4;
        Assert.True(a.AsSpan(0, 22 * row).SequenceEqual(b.AsSpan(0, 22 * row)));
        Assert.False(a.AsSpan(22 * row, 22 * row).SequenceEqual(b.AsSpan(22 * row, 22 * row)));
    });

    // A LONG TITLE FLOWS AROUND THE PAGE'S BUTTONS (task 5046fbdb; the owner: "long title, space not utilized correctly",
    // option C). Its first line sits between the tile and the buttons and ends before them; the rest starts under the tile,
    // on the state row's edge, and runs to the header's right end, under the buttons. Opened, it takes fewer lines than
    // the same title in the old column beside the buttons.
    [Fact]
    public void A_long_title_runs_under_the_buttons_after_its_first_line() => StaThread.Run(() =>
    {
        using var t = OpenPageTitled(LongTitle, out _);
        var title = PageTitleOf(t);
        var block = title.Block;
        var head = Inside(t.Window.InboxPageContent!).OfType<PageHeadFlow>().Single();
        var strip = PageStrip(t);
        var stripLeft = PlaceIn(strip, head).X;
        var blockLeft = PlaceIn(block, head).X;
        // Where the first line ends: the break that follows it, in the block's own coordinates.
        var firstLineEnd = block.Inlines.OfType<System.Windows.Documents.LineBreak>().Single().ContentStart
            .GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward).X;
        var spacer = ((System.Windows.Documents.InlineUIContainer)block.Inlines.FirstInline).Child.RenderSize.Width;
        Console.WriteLine($"MEASURED: head {head.ActualWidth:0.#}, block at {blockLeft:0.#} {block.ActualWidth:0.#} wide, " +
            $"spacer {spacer:0.#}, first line ends at {blockLeft + firstLineEnd:0.#}, strip at {stripLeft:0.#}");

        Assert.True(title.Flows);
        Assert.Equal(TasksWindow.PageStateLeft, blockLeft, 1);
        Assert.True(blockLeft + block.ActualWidth >= head.ActualWidth - 5);
        Assert.True(blockLeft + firstLineEnd <= stripLeft);
        // The first line starts after the tile, where the title started before.
        Assert.True(blockLeft + spacer >= TasksWindow.PageStateLeft + 28);
        // The title's box reaches over the tile, but the tile is drawn above it: a press on the tile's middle reaches the
        // tile (its recheck button and tooltip), not the title's fold (the review of this change).
        var tile = Inside(head).OfType<Border>().Single(b => Equals(b.Tag, TasksWindow.InboxMarkTag));
        var hit = VisualTreeHelper.HitTest(head, tile.TranslatePoint(new Point(tile.ActualWidth / 2, tile.ActualHeight / 2), head))?.VisualHit;
        Assert.NotNull(hit);
        Assert.False(IsWithin(hit!, block));
        Assert.True(IsWithin(hit!, tile));

        PressTitle(title);
        t.Window.UpdateLayout();
        // The same title in the column the buttons used to leave it.
        var column = new TextBlock
        {
            Text = LongTitle, FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight,
            LineHeight = block.LineHeight, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = TextWrapping.Wrap,
        };
        column.Measure(new Size(stripLeft - blockLeft - spacer - 4, double.PositiveInfinity));
        Console.WriteLine($"MEASURED: opened {block.ActualHeight / block.LineHeight:0.#} lines, the column {column.DesiredSize.Height / block.LineHeight:0.#}");
        Assert.True(block.ActualHeight < column.DesiredSize.Height);
    });
}
