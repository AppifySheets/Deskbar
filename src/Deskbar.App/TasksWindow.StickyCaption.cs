using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE STICKY WORKSPACE CAPTION (Deskbar task be3a861f, Petre: "when scrolling, always keep the group at the top, so i always
// know which workspace i am in and can collapse it").
//
// WHAT: grouped under "Everywhere", the Inbox draws each workspace's lines under its caption (TasksWindow.Inbox.cs,
// WorkspaceCaption). Scrolled into a long block, that caption is gone above the top edge, and with it both the name of the
// workspace the lines belong to and the button that folds it. So while a block's own caption is above the top edge and
// some of the block is still in sight, a copy of that caption is held at the top of the list: the StickyCaption border,
// laid over the scroller in TasksWindow.xaml.
//
// HOW IT FOLLOWS THE SCROLL: DrawInbox records every caption it draws with the last element of its block (StickyRun). On
// every ScrollChanged (a scroll, a resize or a change of the content all raise it) and once after each draw, the run on
// show is the LAST one whose caption's top is above the viewport's top. Its copy is built only when that run changes, not
// on every scroll step. As the next workspace's caption comes up under it, the copy is pushed up by the overlap (a
// TranslateTransform), so the two never sit on top of each other and the hand-over reads as one caption replacing the
// other, the way sticky headers in a phone's contact list do.
//
// A CLICK FOLDS IT, as a click on the real caption does (TasksBoard.FoldWorkspace, in every tab). Folding from the top
// of a long block takes the block's lines away under the scroll offset, which would leave the list somewhere in the
// workspaces below; so the fold is remembered (stickyFoldPending) and, after the redraw, the list is scrolled to put the
// folded workspace's real caption at the top, where the copy was.
//
// THE WHEEL over the copy scrolls the list: the copy is outside the scroller, so the wheel is passed on to it.
public partial class TasksWindow
{
    // A workspace caption as DrawInbox drew it: the caption's element, the last element of its block (the caption itself
    // when the workspace is folded), and what the copy is built from.
    sealed record StickyRun(FrameworkElement Caption, UIElement Last, TasksView View, InboxWorkspaceRun Run, bool Folded)
    {
        public Guid Key => InboxWorkspaceGroups.FoldKey(Run.Workspace);
    }

    // The captions of the Inbox on show, top to bottom; empty when no workspace caption is drawn (one workspace, the List,
    // the Matrix).
    IReadOnlyList<StickyRun> stickyRuns = [];
    // What the copy in StickyCaption shows now (StickySignature), so the copy is rebuilt only when that changes: a redraw
    // records new runs for the same captions, and rebuilding the copy for each would lose its hover under the mouse.
    string? stickyShown;
    // The workspace folded from the copy, whose real caption is scrolled to the top once the redraw has laid it out, and
    // when that was asked. The ask lapses after two seconds: a fold that redraws nothing (the state already matched) must
    // not leave it to a status pulse minutes later, which would yank the list away from what he reads (review finding).
    (Guid Key, DateTime At)? stickyFoldPending;
    bool stickyWired;

    // Hooks the scroller and the copy once (the first draw), then drops what the last draw recorded.
    //
    // NOT HIDDEN WHILE THE INBOX REDRAWS (Petre on 2.6.219: "it seems to be blinking"). The first version hid the copy here
    // and put it back from RecordStickyRuns' Loaded callback, after the layout pass; WPF renders between the two, so every
    // redraw of the Inbox (any task changing state, several a minute with sessions working) showed one frame without the
    // copy, a blink. Now the Inbox keeps the copy across its redraw: DrawInbox records the new runs in the same pass, and
    // the ScrollChanged of the new layout or the Loaded callback places or hides it against them. Only a view that draws
    // no workspace captions (the List, the Matrix) hides it here.
    void ResetStickyCaption(bool inbox)
    {
        if (!stickyWired)
        {
            stickyWired = true;
            Scroller.ScrollChanged += (_, _) => PlaceStickyCaption();
            // The Stats view and the Matrix hide the scroller without scrolling it: the copy goes with it.
            Scroller.IsVisibleChanged += (_, _) => PlaceStickyCaption();
            // The copy lives outside the scroller: hand the wheel to it, so scrolling over the copy scrolls the list.
            StickyCaption.PreviewMouseWheel += (_, e) =>
            {
                e.Handled = true;
                Scroller.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = Scroller });
            };
        }
        stickyRuns = [];
        if (!inbox) HideStickyCaption();
    }

    // DrawInbox's record of its captions: each caption with the elements it drew after it, up to the next caption or the
    // end of the grouped lines (`groupedEnd`, the Rows count before the hosted sessions are added under them). A group's
    // caption (`groupCaptions`, task 0392de7b) ends the block above it too: it heads the next group, not this workspace.
    void RecordStickyRuns(IReadOnlyList<(int Index, InboxWorkspaceRun Run, bool Folded)> captions, IReadOnlyList<int> groupCaptions,
        int groupedEnd, TasksView view)
    {
        stickyRuns = captions.Select((c, i) =>
        {
            var next = i + 1 < captions.Count ? captions[i + 1].Index : groupedEnd;
            var end = groupCaptions.Where(g => g > c.Index && g < next).DefaultIfEmpty(next).Min();
            return new StickyRun((FrameworkElement)Rows.Children[c.Index], Rows.Children[end - 1], view, c.Run, c.Folded);
        }).ToArray();
        // After the layout pass, when the new rows have their places: the copy for where the list now stands, and the
        // scroll a fold from the copy asked for.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            ScrollToFoldedFromSticky();
            PlaceStickyCaption();
        });
    }

    // Puts the folded workspace's caption at the top of the list (see the header), once, after the fold's redraw.
    void ScrollToFoldedFromSticky()
    {
        if (stickyFoldPending is not { } pending) return;
        stickyFoldPending = null;
        if (DateTime.UtcNow - pending.At > TimeSpan.FromSeconds(2)) return;
        var key = pending.Key;
        stickyRuns.Where(r => r.Key == key).Take(1).ToList()
            .ForEach(r => Scroller.ScrollToVerticalOffset(Math.Max(0, Scroller.VerticalOffset + TopInScroller(r.Caption))));
    }

    // Shows, moves or hides the copy for where the list stands now (see the header).
    void PlaceStickyCaption()
    {
        if (stickyRuns.Count == 0 || Scroller.Visibility != Visibility.Visible || !Rows.IsVisible)
        {
            HideStickyCaption();
            return;
        }
        // The last caption above the top edge: the workspace the top of the list is in. None while the first caption is
        // still in sight (the list's top is above every block, or exactly at the first caption). Half a pixel of slack: a
        // caption scrolled to the top after a fold lands at 0, and DPI rounding can make that -0.x.
        var index = stickyRuns.Select((r, i) => (r, i)).LastOrDefault(x => TopInScroller(x.r.Caption) < -0.5, (null!, -1)).Item2;
        if (index < 0)
        {
            HideStickyCaption();
            return;
        }
        var run = stickyRuns[index];
        var blockBottom = TopInScroller(run.Last) + run.Last.RenderSize.Height;
        // The block scrolled away whole (into the hosted sessions under the last workspace): nothing to name.
        if (blockBottom <= 0)
        {
            HideStickyCaption();
            return;
        }
        if (stickyShown != StickySignature(run)) ShowStickyCopy(run);
        // Pushed up by whatever comes next, the next caption or the end of the grouped lines, once it reaches the copy's
        // bottom edge.
        // A group's caption can come between this block and the next workspace's (task 0392de7b): the block's own bottom
        // then comes first, and the copy is pushed by it rather than covering the group's caption (review finding).
        var next = Math.Min(index + 1 < stickyRuns.Count ? TopInScroller(stickyRuns[index + 1].Caption) : blockBottom, blockBottom);
        // The measured height (ShowStickyCopy measures), not ActualHeight, which is the previous copy's until the next layout.
        var height = StickyCaption.DesiredSize.Height;
        StickyCaption.RenderTransform = new TranslateTransform(0, Math.Min(0, next - height));
        // Clear of the scroll bar, so it stays in sight and takes its clicks. The bar is shown whenever the copy is (the list
        // is scrolled), but Fluent's bar may float over the content and leave ViewportWidth the full width, so the system's
        // scroll bar width is the least kept free.
        StickyCaption.Width = Math.Max(0, Scroller.ActualWidth - StickyBarRoom - Rows.Margin.Left);
        // In line with the real captions, which sit right of the rails' room while the Inbox draws rails (task 0392de7b).
        StickyCaption.Margin = new Thickness(Rows.Margin.Left, 0, 0, 0);
    }

    // The copy of the run's caption: WorkspaceCaption's own, as the first caption of a list draws it (no hairline above),
    // on the list's background with a hairline under it to part it from the lines scrolling beneath.
    void ShowStickyCopy(StickyRun run)
    {
        stickyShown = StickySignature(run);
        StickyCaption.Background = InboxLook.Background;
        StickyCaption.BorderBrush = InboxLook.Hairline;
        StickyCaption.BorderThickness = new Thickness(0, 0, 0, 1);
        StickyCaption.Padding = new Thickness(0, 0, 0, 4);
        var copy = (FrameworkElement)WorkspaceCaption(run.View, run.Run, run.Folded, false, () => stickyFoldPending = (run.Key, DateTime.UtcNow));
        // Tagged apart from the real captions, so whatever looks for a workspace's caption by its tag (the tests' Caption
        // helper) finds the one in the list, not this copy as a second match.
        copy.Tag = StickyTag;
        if (copy is Border { Child: FrameworkElement button }) button.Tag = StickyTag;
        StickyCaption.Child = copy;
        StickyCaption.Visibility = Visibility.Visible;
        // Measured now, so this first placement already pushes it by the right height.
        StickyCaption.Measure(new Size(Math.Max(0, Scroller.ActualWidth - StickyBarRoom - Rows.Margin.Left), double.PositiveInfinity));
    }

    // Everything the copy draws from its run: the workspace (its name and colour are read from the view's places), whether
    // it is folded, its count and, folded, its summary.
    static string StickySignature(StickyRun run)
    {
        var place = run.Run.Workspace.Bind(id => run.View.Places.TryFirst(p => !p.IsGroup && p.Workspace == id));
        var look = place.Map(p => $"{p.Name}{(p.Colour as SolidColorBrush)?.Color}").GetValueOrDefault("");
        return $"{run.Key}|{look}|{run.Folded}|{run.Run.Count}|{FoldedSummary(run.Run)}";
    }

    const string StickyTag = "task-group-sticky";

    // The room kept for the scroll bar right of the copy (see PlaceStickyCaption).
    double StickyBarRoom => Math.Max(Scroller.ActualWidth - Scroller.ViewportWidth, SystemParameters.VerticalScrollBarWidth);

    void HideStickyCaption()
    {
        stickyShown = null;
        StickyCaption.Child = null;
        StickyCaption.Visibility = Visibility.Collapsed;
    }

    // An element's top edge against the viewport's top: negative once it is scrolled above it.
    double TopInScroller(UIElement element) =>
        element.IsVisible ? element.TranslatePoint(new Point(0, 0), Scroller).Y : double.NegativeInfinity;
}
