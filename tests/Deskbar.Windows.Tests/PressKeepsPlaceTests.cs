using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// A press never scrolls the task under the pointer (Deskbar task 929c1ed3, PressKeepsPlace): a read-only message box or a
// nested scroller that takes the keyboard on a press is not scrolled whole into view while the button is down, so a link
// pressed in it is still under the pointer at the release. Without a press WPF's own behaviour stays, and these tests show
// it first: that is the scroll that made the release miss the link.
public class PressKeepsPlaceTests
{
    // A 300 DIP viewer scrolled so that a tall read-only box starts 100 DIP above its bottom edge.
    static (Window Window, ScrollViewer Viewer, RichTextBox Box, ScrollViewer Inner) Laid()
    {
        var document = new FlowDocument();
        document.Blocks.Add(new Paragraph(new Hyperlink(new Run("a link")) { NavigateUri = new Uri("https://example.com") }));
        Enumerable.Range(0, 40).ToList().ForEach(i => document.Blocks.Add(new Paragraph(new Run($"line {i}"))));
        var box = new RichTextBox { Document = document, IsReadOnly = true, IsDocumentEnabled = true, Focusable = true };
        var inner = new ScrollViewer { Height = 250, Content = new Border { Height = 1000 } };
        var stack = new StackPanel();
        stack.Children.Add(new Border { Height = 400 });
        stack.Children.Add(box);
        stack.Children.Add(new Border { Height = 400 });
        stack.Children.Add(inner);
        stack.Children.Add(new Border { Height = 400 });
        var viewer = new ScrollViewer { Content = stack, Height = 300 };
        var window = new Window { Content = viewer, Width = 400, Height = 360, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        viewer.UpdateLayout();
        return (window, viewer, box, inner);
    }

    // Focuses `element` with the viewer at `offset`, and gives back where the viewer is once WPF has settled.
    static double OffsetAfterFocus(Window window, ScrollViewer viewer, UIElement element, double offset)
    {
        window.Focus();
        viewer.ScrollToVerticalOffset(offset);
        viewer.UpdateLayout();
        element.Focus();
        viewer.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        return viewer.VerticalOffset;
    }

    static void WithPress(bool pressing, Action body)
    {
        PressKeepsPlace.Register();
        var (wasPressing, wasSurface) = (PressKeepsPlace.Pressing, PressKeepsPlace.TaskSurface);
        PressKeepsPlace.Pressing = () => pressing;
        PressKeepsPlace.TaskSurface = _ => true;
        try { body(); }
        finally
        {
            PressKeepsPlace.Pressing = wasPressing;
            PressKeepsPlace.TaskSurface = wasSurface;
        }
    }

    [Fact]
    public void Without_a_press_a_box_that_takes_the_keyboard_is_scrolled_into_view() => StaThread.Run(() => WithPress(false, () =>
    {
        var (window, viewer, box, _) = Laid();
        Assert.True(OffsetAfterFocus(window, viewer, box, 200) > 200);
        window.Close();
    }));

    [Fact]
    public void A_press_on_a_box_partly_on_show_leaves_the_page_where_it_was() => StaThread.Run(() => WithPress(true, () =>
    {
        var (window, viewer, box, _) = Laid();
        Assert.Equal(200, OffsetAfterFocus(window, viewer, box, 200), precision: 3);
        Assert.True(box.IsKeyboardFocused);
        window.Close();
    }));

    // A nested viewer (a capped thread) focuses itself on a press on its background: the page around it stays put too.
    [Fact]
    public void A_press_on_a_nested_scroller_partly_on_show_leaves_the_page_where_it_was() => StaThread.Run(() => WithPress(true, () =>
    {
        var (window, viewer, _, inner) = Laid();
        var innerTop = inner.TranslatePoint(new Point(0, 0), (UIElement)viewer.Content).Y;
        var partly = innerTop - viewer.ViewportHeight + 100;
        Assert.Equal(partly, OffsetAfterFocus(window, viewer, inner, partly), precision: 3);
        Assert.True(inner.IsKeyboardFocused);
        window.Close();
    }));

    // The same viewer without a press: WPF scrolls it whole into view, so the test above measures the fix and not a viewer
    // that never moves.
    [Fact]
    public void Without_a_press_a_nested_scroller_that_takes_the_keyboard_is_scrolled_into_view() => StaThread.Run(() => WithPress(false, () =>
    {
        var (window, viewer, _, inner) = Laid();
        var innerTop = inner.TranslatePoint(new Point(0, 0), (UIElement)viewer.Content).Y;
        var partly = innerTop - viewer.ViewportHeight + 100;
        Assert.True(OffsetAfterFocus(window, viewer, inner, partly) > partly);
        Assert.True(inner.IsKeyboardFocused);
        window.Close();
    }));

    // A box someone types into (not read-only) keeps WPF's behaviour: its caret must stay on show.
    [Fact]
    public void An_editable_box_is_left_to_wpf() => StaThread.Run(() => WithPress(true, () =>
    {
        var (window, viewer, box, _) = Laid();
        box.IsReadOnly = false;
        Assert.True(OffsetAfterFocus(window, viewer, box, 200) > 200);
        window.Close();
    }));
}
