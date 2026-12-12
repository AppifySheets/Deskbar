using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Deskbar.App;

// SCROLL TO THE END, IN THE MIDDLE AT THE BOTTOM (Deskbar task 6230c46b; the owner, on a task's page scrolled up into a long
// chat: "let there be a scroll to end, in the middle at the bottom"). A page's chat follows its newest message only while it
// is at its end (KeepPlace, AtPageEnd); once he has scrolled up to read, getting back meant wheeling down the whole way.
// So a round down-arrow button floats over the chat, centred along its bottom edge just above the docked box, and takes the
// chat to its end in one click. It shows only while the chat is NOT at its end (AtPageEnd, the same test the follow uses),
// so at the end, where it would do nothing, it is not in the way of the last message.
//
// It sits in a Grid laid over the page's scroller, not inside the scroller's content, so it stays put while the chat scrolls.
// Shared by a task's page (DrawInboxPage) and the manager's (DrawManagerPage), both of which fill their DockPanel with the
// Grid this returns instead of the bare scroller.
public partial class TasksWindow
{
    /// <summary>The scroll-to-end button's Tag, for the tests.</summary>
    internal const string ScrollToEndTag = "page-scroll-to-end";

    internal const string ScrollToEndText = "Scroll to the end";

    // The button's circle: as wide as the docked Claude button is tall plus a little, so it reads as a button and not a dot.
    const double ScrollToEndSize = 32;

    // Down arrow in Segoe Fluent Icons / MDL2 (U+E74B, "Down").
    const string ScrollToEndGlyph = "";

    // The scroller with the button laid over its bottom middle. The press also ends any held place (pageHold), the same as
    // his own wheel or key would, so KeepPlace does not pull the chat back up to where he was reading.
    Grid WithScrollToEnd(ScrollViewer scroller)
    {
        var circle = new Border
        {
            Width = ScrollToEndSize,
            Height = ScrollToEndSize,
            CornerRadius = new CornerRadius(ScrollToEndSize / 2),
            Background = InboxLook.RaisedHot,
            BorderBrush = InboxLook.StrongLine,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = ScrollToEndGlyph,
                FontFamily = IconFont,
                FontSize = 14,
                Foreground = InboxLook.Ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var button = Flat(circle, ScrollToEndText, () =>
        {
            if (ReferenceEquals(scroller, pageScroller)) pageHold = null;
            scroller.ScrollToEnd();
        }, new Thickness(0));
        button.Background = Brushes.Transparent;
        button.ToolTip = ScrollToEndText;
        button.Tag = ScrollToEndTag;
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Bottom;
        // Clear of the last line of the chat's bottom edge and of the scroll bar's lower arrow.
        button.Margin = new Thickness(0, 0, 0, 10);
        button.Visibility = Visibility.Collapsed;
        // The button lies over the chat but is not inside its scroller, so a wheel turned with the pointer on it would
        // otherwise go nowhere: hand it on to the scroller, as if the pointer were on the chat underneath.
        button.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            scroller.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = scroller });
        };

        // Shown while the chat is away from its end. Every scroll, resize and change of content raises ScrollChanged, so
        // this one handler covers his scrolling, a new message arriving and the box growing alike. Only the scroller's own
        // event counts: a nested scroller (a capped thread, the unread list) bubbles its ScrollChanged up through here too.
        scroller.ScrollChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, scroller)) return;
            button.Visibility = AtPageEnd(scroller.VerticalOffset, scroller.ScrollableHeight) ? Visibility.Collapsed : Visibility.Visible;
        };

        var grid = new Grid();
        grid.Children.Add(scroller);
        grid.Children.Add(button);
        return grid;
    }
}
