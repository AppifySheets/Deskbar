using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using Deskbar.Windows.Monitoring;
using Line = Deskbar.Core.Overview.FocusRings.Line;

namespace Deskbar.App;

// SEEING WHERE A NEW WINDOW WENT (task 33cb17a9, option A of "D"). Petre: "i find it's uncomfortable new windows appear
// randomly and i can't follow what just happened". The Tiler now lands a newcomer in one fixed column (TileLanding) and
// announces it (Tiler.Arrivals, wired by App to ShowArrival). This draws what the approved mockup shows
// (https://claude.ai/artifact/AR8nmykiwBx2XQEXxc1RLo):
//
//   * RING: a thick line (RingPixels) round the new tile in the workspace's colour. It pulses twice and fades out over
//     two seconds; the ordinary focus ring (WindowRings) stays after it.
//   * GHOSTS: for each tile the newcomer moved or shrank, a dashed grey outline at its old rectangle that slides to its
//     new one in a quarter of a second (GhostSlide), then fades (by GhostGone).
//   * LABEL: "<app> opened here · Break out · Undo" at the top of the new tile (ArrivalLabel) for six seconds
//     (LabelFor), longer while the pointer is over it. Undo floats the window (Tiler.SetFloating), which hands the
//     screen its layout from before the arrival back (Tiler.Rejoin.cs) and leaves the window where it is, free. Break
//     out (task ac32dd7a) moves the window to a new workspace of its own and takes you there
//     (WorkspaceManager.BreakOutWindow); the screen it left gets its old layout back the same way.
//
// One flash at a time: a newer arrival ends the older one's at once, so two windows opening together never leave a ring
// on the first that no longer means anything. The rectangles are the Tiler's slots (TileArrivalNotice), the place the
// windows are moving to, so the flash is drawn at once and does not wait for them.
//
// All of it is the overlay RingFrame already is for the focus ring of a maximized window (click-through, never
// activated, never listed) plus the label, which takes clicks. Nothing here moves or activates any window.
public partial class FloatingBar
{
    // How long each part lasts. Starting numbers from the mockup, for Petre to try live.
    static readonly TimeSpan RingPulses = TimeSpan.FromSeconds(1.2), RingGone = TimeSpan.FromSeconds(2);
    static readonly TimeSpan GhostSlide = TimeSpan.FromSeconds(0.25), GhostFade = TimeSpan.FromSeconds(0.6), GhostGone = TimeSpan.FromSeconds(1.5);
    static readonly TimeSpan LabelFor = TimeSpan.FromSeconds(6);

    // The ring's and ghosts' thickness and the label's distance from the tile's top, in DIPs (physical pixels at 100%),
    // drawn at the scale of the screen the new tile is on (ScaledPixels, ArrivalLabel.Place).
    const int RingPixels = 5, GhostPixels = 2, LabelInsetDip = 12;

    // The ghosts' grey: the mockup's #9AA4B8, readable on dark and light windows alike.
    const string GhostColour = "#9AA4B8";

    // The workspace colour when the workspace has none (its colour set to none, or not on the bar yet).
    const string FallbackColour = "#5B8DEF";

    // --- "Float this window", on the window icon menu ------------------------------------------------------------
    //
    // The menu's twin of Undo, for later: takes the window out of tiling until it closes or is dragged back into the
    // tiles (Tiler.Float.cs). App hands in two lambdas that read the Tiler when asked, as for TileLockOf. None when the
    // window is neither a tile nor floating, which hides the item.
    internal Func<WindowHandle, Maybe<bool>> FloatOf { get; init; } = _ => Maybe<bool>.None;

    internal Func<WindowHandle, bool, Result> SetFloating { get; init; } = (_, _) => Result.Failure("Tiling is not running.");

    // As TileLockItem: built once with the menu (LazyMenus), visibility and tick read again each time it opens, the flip
    // read at CLICK time. `deskbar.cmd float <hwnd> on|off` is the pipe's twin.
    MenuItem FloatItem(WindowHandle window, ContextMenu menu)
    {
        var item = new MenuItem { Header = "Float this window", IsCheckable = true, Icon = MenuGlyph("⧉") };
        void Show()
        {
            var state = FloatOf(window);
            item.Visibility = state.HasValue ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            item.IsChecked = state.GetValueOrDefault(false);
        }
        Show();
        menu.Opened += (_, _) => Show();
        item.Click += (_, _) => Report(SetFloating(window, !FloatOf(window).GetValueOrDefault(false)));
        return item;
    }

    // --- the flash --------------------------------------------------------------------------------------------------

    RingFrame? arrivalRing;
    IReadOnlyList<(RingFrame Frame, WindowHandle Window, WindowRect From, WindowRect To)> arrivalGhosts = [];
    ArrivalLabel? arrivalLabel;
    DispatcherTimer? arrivalClock;
    DateTime arrivalStart;
    Maybe<WindowHandle> arrivalWindow = Maybe<WindowHandle>.None;

    // Draws the flash for one arrival (see the header). Called on the UI thread by the Tiler's notice.
    //
    // NEVER THROWS (review of task 33cb17a9). It makes 2 + N windows, and creating a window can fail on this machine
    // ("Not enough memory resources" from HwndWrapper, docs/claude/traps.md). A throw escaping here would end the Rx
    // subscription for good, so no later arrival would ever flash, and a ring shown before the throw would stay on
    // screen with no clock to close it. So a failure closes whatever was made and is traced.
    internal void ShowArrival(TileArrivalNotice notice)
    {
        try { Flash(notice); }
        catch (Exception ex)
        {
            EndArrival();
            if (ClickTrace.On) ClickTrace.Write($"arrival flash {notice.Window.Value:X} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    void Flash(TileArrivalNotice notice)
    {
        EndArrival();
        // The tile options pill of the same window would sit on the label (FloatingBar.TileOptions.cs): it goes.
        if (tileOptionsWindow.HasValue && tileOptionsWindow.Value == notice.Window) EndTileOptions();
        if (!notice.After.TryGetValue(notice.Window, out var slot)) return;
        var colour = ArrivalColourOf(notice.Workspace);
        var target = (nint)notice.Window.Value;
        arrivalWindow = notice.Window;
        arrivalStart = DateTime.UtcNow;
        // The clock first, so whatever is shown below is closed on time even if a later window fails to open.
        arrivalClock = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        arrivalClock.Tick += (_, _) => ArrivalTick();
        arrivalClock.Start();

        arrivalRing = new RingFrame();
        arrivalRing.Show();
        arrivalRing.Place(RectOf(slot), colour, target, ScaledPixels(RingPixels, target));

        arrivalGhosts = notice.Moved
            .Select(m =>
            {
                var frame = new RingFrame();
                frame.Show();
                frame.Place(RectOf(m.From), GhostColour, (nint)m.Window.Value, ScaledPixels(GhostPixels, (nint)m.Window.Value), Line.Dashed);
                return (frame, m.Window, m.From, m.To);
            })
            .ToList();

        arrivalLabel = new ArrivalLabel($"{AppNameOf(notice.Window)} opened here",
            (Color)ColorConverter.ConvertFromString(colour), () => UndoArrival(notice.Window), () => BreakOutArrival(notice.Window));
        arrivalLabel.Show();
        arrivalLabel.Place(RectOf(slot), LabelInsetDip);
        if (ClickTrace.On)
            ClickTrace.Write($"arrival flash {notice.Window.Value:X} on screen {notice.Screen}, {notice.Moved.Count} tile(s) moved, colour {colour}");
    }

    // One frame of the flash: the ring's pulse and fade, the ghosts' slide and fade, and the label's time. Each part is
    // closed when its time is up; the clock stops once nothing is left.
    void ArrivalTick()
    {
        var t = DateTime.UtcNow - arrivalStart;

        if (arrivalRing is { } ring)
        {
            if (t >= RingGone) { ring.Close(); arrivalRing = null; }
            else ring.Opacity = t < RingPulses
                // Two pulses: full, dimmed to 40%, full, dimmed, full.
                ? 0.7 + 0.3 * Math.Cos(2 * Math.PI * t.TotalSeconds / (RingPulses.TotalSeconds / 2))
                : 1 - (t - RingPulses).TotalSeconds / (RingGone - RingPulses).TotalSeconds;
        }

        if (arrivalGhosts.Count > 0)
        {
            if (t >= GhostGone)
            {
                arrivalGhosts.ToList().ForEach(g => g.Frame.Close());
                arrivalGhosts = [];
            }
            else
                arrivalGhosts.ToList().ForEach(g =>
                {
                    var k = Math.Min(1, t.TotalSeconds / GhostSlide.TotalSeconds);
                    g.Frame.Place(RectOf(Between(g.From, g.To, k)), GhostColour, (nint)g.Window.Value, ScaledPixels(GhostPixels, (nint)g.Window.Value), Line.Dashed);
                    g.Frame.Opacity = t < GhostFade ? 1 : 1 - (t - GhostFade).TotalSeconds / (GhostGone - GhostFade).TotalSeconds;
                });
        }

        if (arrivalLabel is { IsMouseOver: false } label && t >= LabelFor)
        {
            label.Close();
            arrivalLabel = null;
        }

        if (arrivalRing is null && arrivalGhosts.Count == 0 && arrivalLabel is null) EndArrival();
    }

    // Undo on the label: float the window, which gives the screen its layout back, and end the flash.
    void UndoArrival(WindowHandle window)
    {
        if (ClickTrace.On) ClickTrace.Write($"arrival undo {window.Value:X}");
        EndArrival();
        Report(SetFloating(window, true));
    }

    // Break out on the label (task ac32dd7a): end the flash, then the menu's "Break out to a new workspace" move, which
    // makes a workspace below this one, moves the window there and switches you into it. The flash ends first so no
    // ring or label is left over the screen you are leaving.
    void BreakOutArrival(WindowHandle window)
    {
        if (ClickTrace.On) ClickTrace.Write($"arrival break-out {window.Value:X}");
        EndArrival();
        Report(manager.BreakOutWindow(window));
    }

    // Closes whatever is left of the flash and stops its clock. Safe to call with nothing up.
    void EndArrival()
    {
        arrivalClock?.Stop();
        arrivalClock = null;
        arrivalRing?.Close();
        arrivalRing = null;
        arrivalGhosts.ToList().ForEach(g => g.Frame.Close());
        arrivalGhosts = [];
        arrivalLabel?.Close();
        arrivalLabel = null;
        arrivalWindow = Maybe<WindowHandle>.None;
    }

    // The workspace's colour as the focus ring draws it (RingColourOf), from the overview the bar last drew.
    string ArrivalColourOf(Guid workspace) =>
        lastOverview is { } overview && overview.Workspaces.FirstOrDefault(w => w.Workspace.Id == workspace) is { } group
            ? RingColourOf(overview, group) ?? FallbackColour
            : FallbackColour;

    // What the label calls the window's app: the exe's description ("Microsoft Edge"), else its process name. Read once
    // per exe; a file that cannot be read gives the process name.
    readonly Dictionary<string, string> appNames = new(StringComparer.OrdinalIgnoreCase);

    string AppNameOf(WindowHandle window)
    {
        var info = lastOverview?.Workspaces.SelectMany(w => w.Running).Select(r => r.Window).FirstOrDefault(w => w.Handle == window);
        if (info is null) return "A window";
        if (info.ProcessPath is not { } path) return info.ProcessName;
        if (appNames.TryGetValue(path, out var known)) return known;
        var name = info.ProcessName;
        try
        {
            var description = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            if (!string.IsNullOrEmpty(description)) name = description;
        }
        catch (Exception) { }
        return appNames[path] = name;
    }

    // RingFrame.Place takes PHYSICAL pixels and turns them into DIPs at the scale of the window it outlines, but the
    // newcomer is often still on the screen it opened on while its slot is on another (the screen of the window you used
    // last). Passing pixels at the window's own scale makes the DIPs come out as `dip` whatever that scale is, and the
    // frame, moved onto the slot's screen, then draws them at that screen's scale (review of task 33cb17a9).
    static int ScaledPixels(int dip, nint window)
    {
        var dpi = NativeMethods.GetDpiForWindow(window);
        return Math.Max(1, (int)Math.Round(dip * (dpi == 0 ? 96 : dpi) / 96.0));
    }

    static NativeMethods.RECT RectOf(WindowRect r) => new() { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };

    // The rectangle `k` of the way from `from` to `to` (0 to 1), eased out so the slide settles gently.
    static WindowRect Between(WindowRect from, WindowRect to, double k)
    {
        var e = 1 - Math.Pow(1 - k, 3);
        int Lerp(int a, int b) => (int)Math.Round(a + (b - a) * e);
        return new WindowRect(Lerp(from.Left, to.Left), Lerp(from.Top, to.Top), Lerp(from.Right, to.Right), Lerp(from.Bottom, to.Bottom));
    }
}
