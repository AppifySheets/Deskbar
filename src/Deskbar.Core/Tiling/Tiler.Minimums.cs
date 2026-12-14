using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// A WINDOW THAT WILL NOT GO AS SMALL AS ITS TILE (#398). Seen while filming on 2026-11-22: three tiles side by side at
// 125%, and Edge will not go narrower than about 627 px, so it kept a frame about 100 px wider than its column and
// overlapped its neighbour while the other windows kept their columns. The spec's rule for such a window was "accept
// what the window ends up as, do not retry in a loop" (Tiler.Given), which kept the Tiler from fighting the app but
// left the overlap.
//
// Now the frame it kept is taken as its minimum, and its screen is laid out again with that minimum: GridLayout gives
// its cell at least that size and takes the room from the cells beside it in the same split, as far as they can spare
// it (GridLayout.Fit). Learned rather than asked: WM_GETMINMAXINFO carries a pointer into the receiving process, so
// another process cannot send it, and the frame a window keeps is the answer the window actually gives.
//
// Learned only from a Place the window ANSWERED (it moved: Given.Answered) for the slot it has now, and only by more
// than Slack pixels, so a frame off by a border's width is not a minimum. Never from a window the backstop left alone,
// since that frame is wherever the user put it, not what it insists on. Kept per screen, because a minimum is in
// physical pixels and another screen has another scale; a window that moves screens learns again there. Forgotten
// when the window closes or leaves the tiled board (Forget), and when Deskbar restarts: it is relearned on the first
// re-tile, at the cost of one overlap that is put right at once.
//
// A WINDOW THAT WILL NOT GO AS BIG AS ITS TILE (Deskbar task 7086a39e, Petre: "these windows shouldn't be allowed to grow
// wider than the max width of the chat so they can give space to other windows"). The mirror case: a task window in the
// Inbox look goes no wider than its chat column (TaskDetailWindow.Inbox.cs sets its MaxWidth), so in a wide tile it kept
// a frame far narrower than the tile and the rest of the tile sat empty. The frame it kept is taken as its MAXIMUM, and
// its screen is laid out again: GridLayout cuts its cell down to that and gives the room to the cells beside it in the
// same split (GridLayout.Trim). Learned under the same rules as a minimum, but only from a shortfall of more than
// MaximumSlack, much more than Slack: a console window rounds its width down to whole character cells, a step of about
// ten to twenty pixels, and taking that for a maximum would narrow its tile for good. A maximum only ever shrinks and is
// forgotten with the minimum (Forget). A window whose maximum is lifted grows by nothing on its own, so nothing would
// tell the Tiler: a task window leaving the Inbox look says so itself, through ForgetLimits.
public sealed partial class Tiler
{
    // More than this past its slot, in physical pixels, and the frame is a minimum rather than a rounding difference.
    const int Slack = 8;

    // More than this short of its slot, in physical pixels, and the frame is a maximum rather than a window rounding its
    // size to its own step (a console's character cells).
    const int MaximumSlack = 48;

    // Each window's learned minimum and the screen it was learned on.
    readonly Dictionary<WindowHandle, (int Screen, TileMinimum Minimum)> minimums = [];

    // Each window's learned maximum and the screen it was learned on.
    readonly Dictionary<WindowHandle, (int Screen, TileMaximum Maximum)> maximums = [];

    // The minimum of each window on `screen`, in the windows' order, for GridLayout; null for none.
    IReadOnlyList<TileMinimum?> MinimumsOn(TileScreen screen, IReadOnlyList<WindowHandle> windows) =>
        windows.Select(w => minimums.TryGetValue(w, out var known) && known.Screen == screen.Number ? known.Minimum : null).ToList();

    // The maximum of each window on `screen`, in the windows' order, for GridLayout; null for none.
    IReadOnlyList<TileMaximum?> MaximumsOn(TileScreen screen, IReadOnlyList<WindowHandle> windows) =>
        windows.Select(w => maximums.TryGetValue(w, out var known) && known.Screen == screen.Number ? known.Maximum : null).ToList();

    // After a screen's windows were placed: notes each one that kept a frame bigger than its slot, or far smaller. True
    // when a minimum was learned or grew, or a maximum was learned or shrank, so the screen has to be laid out again.
    bool LearnMinimums(TileScreen screen, IReadOnlyDictionary<WindowHandle, WindowRect> slots, IReadOnlySet<WindowHandle> maximized) =>
        slots.Where(pair => !maximized.Contains(pair.Key) && !leftAlone.Contains(pair.Key))
            .Select(pair => Learn(screen, pair.Key, pair.Value))
            .Aggregate(false, (any, learned) => any | learned);

    bool Learn(TileScreen screen, WindowHandle window, WindowRect slot) =>
        LearnMinimum(screen, window, slot) | LearnMaximum(screen, window, slot);

    bool LearnMinimum(TileScreen screen, WindowHandle window, WindowRect slot)
    {
        if (!given.TryGetValue(window, out var last) || !last.Answered || last.Slot != slot) return false;
        var wider = last.Accepted.Width > slot.Width + Slack;
        var taller = last.Accepted.Height > slot.Height + Slack;
        if (!wider && !taller) return false;

        var known = minimums.TryGetValue(window, out var held) && held.Screen == screen.Number ? held.Minimum : new TileMinimum(0, 0);
        var learned = new TileMinimum(
            wider ? Math.Max(known.Width, last.Accepted.Width) : known.Width,
            taller ? Math.Max(known.Height, last.Accepted.Height) : known.Height);
        if (learned == known) return false;

        minimums[window] = (screen.Number, learned);
        trace?.Invoke($"tile: {window.Value:X} will not go below {learned.Width}x{learned.Height} on screen {screen.Number}, making room for it");
        return true;
    }

    // The mirror of LearnMinimum: a window that kept a frame more than MaximumSlack short of its slot on an axis will go
    // no bigger than that frame there.
    bool LearnMaximum(TileScreen screen, WindowHandle window, WindowRect slot)
    {
        if (!given.TryGetValue(window, out var last) || !last.Answered || last.Slot != slot) return false;
        var narrower = last.Accepted.Width < slot.Width - MaximumSlack;
        var shorter = last.Accepted.Height < slot.Height - MaximumSlack;
        if (!narrower && !shorter) return false;

        var known = maximums.TryGetValue(window, out var held) && held.Screen == screen.Number ? held.Maximum : new TileMaximum(null, null);
        var learned = new TileMaximum(
            narrower ? Math.Min(known.Width ?? int.MaxValue, last.Accepted.Width) : known.Width,
            shorter ? Math.Min(known.Height ?? int.MaxValue, last.Accepted.Height) : known.Height);
        if (learned == known) return false;

        maximums[window] = (screen.Number, learned);
        trace?.Invoke($"tile: {window.Value:X} will not go above {learned.Width?.ToString() ?? "any"}x{learned.Height?.ToString() ?? "any"} on screen {screen.Number}, giving the rest to its neighbours");
        return true;
    }

    /// <summary>
    /// Forgets what the Tiler learned of the window's size limits and lays its screen out again. For a window of this
    /// process whose limits just changed: a task window leaving the Inbox look drops its width cap (task 7086a39e), and
    /// its tile would otherwise stay cut to the old one, a split dragged wider included.
    /// </summary>
    public void ForgetLimits(WindowHandle window) => Run($"forget limits {window.Value:X}", () =>
    {
        if (!minimums.ContainsKey(window) && !maximums.ContainsKey(window)) return;
        ForgetMinimum(window);
        trace?.Invoke($"tile: {window.Value:X} limits forgotten, learned again from its next place");
        if (Acting().TryGetValue(out var workspace) && Board.ScreenOf(window).TryGetValue(out var number))
            Retile(workspace, [number]);
    });

    // Both limits go together: a window that closes or leaves the board is learned again from scratch.
    void ForgetMinimum(WindowHandle window)
    {
        minimums.Remove(window);
        maximums.Remove(window);
    }
}
