using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Deskbar.App;

// "OPEN IN A NEW WORKSPACE" ON A LINK'S HOVER (Deskbar task 05724df6). Petre: on a task's chat, hovering a link offers
// "Open in a new workspace"; he picked a hover button over an item on the link's right-click menu. The click goes to
// TasksBoard.OpenLinkInNewWorkspace through the opener the document was rendered with (MarkdownBlocks.Render's
// openInNewWorkspace), which makes the workspace, moves the task's window in and opens the link there.
//
// What it looks like and where: a small dark pill with the words, just ABOVE the start of the link, so it covers neither
// the link's own text nor its hover text (the address, which opens under the pointer). It shows as soon as the pointer
// is on the link, with no delay: it is small and out of the way, and a delay would make it a chore to reach.
//
// How it closes: when the pointer leaves the link, it waits LeaveGrace before closing, so the pointer can travel from the
// link up to the pill; entering the pill stops the wait, and leaving the pill starts it again. A click on it closes it.
// A redraw that replaces the document while the pill is open leaves it standing until the pointer moves off it, and its
// click still works: it holds the address, the window read on the hover and the opener, not the link.
//
// One pill per UI thread, reused, as the copy note is (MarkdownBlocks, "The note at the pointer"): a hover on a second
// link moves it there. It is a Popup, not a ToolTip, because a ToolTip closes when the pointer moves onto it. A popup has
// no owner window, so OwnToolTips lifts it above the bar and the tasks panel after their once-a-second climb, as it does
// the app's hover text (task d4695a97); otherwise the panel's climb would cover the very pill drawn on it.
internal static class LinkWorkspaceButton
{
    /// <summary>The pill's words.</summary>
    internal const string Text = "Open in a new workspace";

    // Long enough for the pointer to cross from the link to the pill above it; short enough that it is gone by the time
    // the eye has moved on.
    static readonly TimeSpan LeaveGrace = TimeSpan.FromMilliseconds(350);

    static readonly Brush Fill = Frozen(Color.FromRgb(0x2A, 0x2C, 0x33));
    static readonly Brush HoverFill = Frozen(Color.FromRgb(0x3A, 0x3D, 0x46));
    static readonly Brush Edge = Frozen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    static readonly Brush Ink = Frozen(Color.FromRgb(0xE6, 0xE6, 0xE6));

    [ThreadStatic] static Popup? popup;
    [ThreadStatic] static DispatcherTimer? closer;
    // What the open pill's click does: the address and the opener of the link it was last shown for.
    [ThreadStatic] static Action? click;

    /// <summary>This thread's pill, for the tests; null until the first hover here.</summary>
    internal static Popup? PillOnThisThread => popup;

    /// <summary>
    /// Gives <paramref name="link"/> the pill on hover. <paramref name="open"/> gets the address and the handle of the
    /// window the link is shown in (0 when it is shown in none), the window that goes along to the new workspace.
    /// </summary>
    internal static void Attach(Hyperlink link, Uri uri, Action<Uri, nint> open)
    {
        // The window is read on the hover, not on the click: a redraw while the pointer rests on the pill takes the link's
        // box out of its window, and the click would then find no window to take along (code review). Only the handle and
        // the address are held, never the link, so a closed window is not kept alive by the pill either.
        link.MouseEnter += (_, _) =>
        {
            var window = WindowOf(link);
            Show(link, () => open(uri, window));
        };
        link.MouseLeave += (_, _) => CloseSoon();
    }

    /// <summary>What a click on the pill does, for the tests: as if it were clicked. False when no pill is open.</summary>
    internal static bool ClickForTest()
    {
        if (popup is not { IsOpen: true } || click is not { } act) return false;
        Close();
        act();
        return true;
    }

    static void Show(Hyperlink link, Action act)
    {
        // A link not shown in any box (a document rendered for a test, or one a redraw has dropped) has nowhere to stand.
        if (HostOf(link) is not FrameworkElement { IsLoaded: true } host) return;
        var pill = popup ??= Pill();
        closer?.Stop();
        click = act;
        pill.IsOpen = false;
        pill.PlacementTarget = host;
        // Above the link's FIRST character, its left edge there. Not its last: a link that wraps ends on a later line, and
        // "above the end" is then the link's own first line, so the pill would sit on the link under the pointer and the
        // next click meant for the link would make a workspace (code review). The rectangle is in the box's coordinates
        // (GetCharacterRect transforms into the RichTextBox), which is what PlacementTarget = host wants. An empty one
        // (the layout has not placed the text yet) falls back to the pointer, where the pill is at least near the link.
        var start = link.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        if (start.IsEmpty || double.IsInfinity(start.Top))
        {
            pill.Placement = PlacementMode.Mouse;
            pill.PlacementRectangle = Rect.Empty;
        }
        else
        {
            pill.Placement = PlacementMode.Top;
            pill.PlacementRectangle = start;
        }
        pill.IsOpen = true;
    }

    static void CloseSoon()
    {
        var timer = closer ??= NewCloser();
        timer.Stop();
        timer.Start();
    }

    static DispatcherTimer NewCloser()
    {
        var timer = new DispatcherTimer { Interval = LeaveGrace };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            // Still on the pill: it stays, and its own MouseLeave starts the wait again.
            if (popup?.Child is { IsMouseOver: true }) return;
            Close();
        };
        return timer;
    }

    static void Close()
    {
        closer?.Stop();
        if (popup is null) return;
        popup.IsOpen = false;
        // Let go of the box it last stood by and of the click's opener (which holds the task window), so a task window
        // closed after a hover is not kept alive by the pill. Both callers take the click before they close.
        popup.PlacementTarget = null;
        click = null;
    }

    static Popup Pill()
    {
        var face = new Border
        {
            Background = Fill,
            BorderBrush = Edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 3),
            Margin = new Thickness(0, 0, 0, 2),
            Cursor = Cursors.Hand,
            Child = new TextBlock { Text = Text, Foreground = Ink, FontSize = 11.5, FontFamily = new FontFamily("Segoe UI") },
        };
        face.MouseEnter += (_, _) =>
        {
            closer?.Stop();
            face.Background = HoverFill;
        };
        face.MouseLeave += (_, _) =>
        {
            face.Background = Fill;
            CloseSoon();
        };
        // A release, not a press: the pill is its own window, with no text editor under it taking the press for a
        // selection, and a release lets a press that slides off the pill change its mind.
        face.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (click is not { } act) return;
            Close();
            act();
        };
        var made = new Popup { Child = face, AllowsTransparency = true, StaysOpen = true, Focusable = false, PopupAnimation = PopupAnimation.None };
        OwnToolTips.Track(made);
        return made;
    }

    // The window a link is shown in, by its handle; 0 when it is in none.
    static nint WindowOf(Hyperlink link) =>
        HostOf(link) is { } host && Window.GetWindow(host) is { } window ? new WindowInteropHelper(window).Handle : 0;

    // The control a document element is shown in: up the logical tree to the first UIElement (MarkdownBlocks.HostOf).
    static UIElement? HostOf(DependencyObject element) =>
        LogicalTreeHelper.GetParent(element) switch
        {
            UIElement host => host,
            null => null,
            var parent => HostOf(parent),
        };

    static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(Theme.Paint(color));
        brush.Freeze();
        return brush;
    }
}
